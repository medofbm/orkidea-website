using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Orkideya.Application.Orders;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Orkideya.Data;
using Orkideya.Models;
using Orkideya.Services;

namespace Orkideya.Areas.Admin.Controllers
{
    [Area("Admin")]
    [Authorize(Roles = "Admin")]
    public class OrdersController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly ExcelExportService _excelService;
        private readonly OrderStatusService _statusService;
        private readonly ILogger<OrdersController> _logger;

        public OrdersController(ApplicationDbContext context, ExcelExportService excelService, OrderStatusService statusService, ILogger<OrdersController> logger)
        {
            _context = context;
            _excelService = excelService;
            _statusService = statusService;
            _logger = logger;
        }

        /// <summary>
        /// Orders Index with filtering
        /// </summary>
        public async Task<IActionResult> Index(string status = "all", string search = "", int page = 1, string source = "all")
        {
            if (!ModelState.IsValid || page < 1 || !OrderListFilter.TryCreate(status, search, out var filter, source))
                return BadRequest("بيانات البحث أو رقم الصفحة غير صالح.");
            var result = await new OrderListQuery(_context).PageAsync(filter, page, HttpContext.RequestAborted);
            ViewBag.CurrentStatus = filter.Status;
            ViewBag.SearchTerm = filter.Search;
            ViewBag.Source = filter.Source;
            ViewBag.TotalOrders = result.Total;
            ViewBag.CurrentPage = result.Page;
            ViewBag.TotalPages = result.Pages;
            ViewBag.PageSize = result.PageSize;
            var orderIds = result.Orders.Select(o => o.OrderId).ToArray();
            ViewBag.DeliveryIds = (await _context.OrderDeliveries.AsNoTracking().Where(d => orderIds.Contains(d.OrderId))
                .Select(d => d.OrderId).ToListAsync()).ToHashSet();

            // Counts use the same search and source scope as the table; status tabs remain comparable.
            var scoped = new OrderListQuery(_context).Matching(filter with { Status="all" });
            ViewBag.AllCount = await scoped.CountAsync();
            ViewBag.PendingCount = await scoped.CountAsync(o => o.Status == "Pending");
            ViewBag.ProcessingCount = await scoped.CountAsync(o => o.Status == "Processing");
            ViewBag.ShippedCount = await scoped.CountAsync(o => o.Status == "Shipped");
            ViewBag.DeliveredCount = await scoped.CountAsync(o => o.Status == "Delivered");
            ViewBag.CancelledCount = await scoped.CountAsync(o => o.Status == "Cancelled");

            return View(result.Orders);
        }

        /// <summary>
        /// Order Details
        /// </summary>
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var order = await _context.Orders.Include(o=>o.Creation)
                .FirstOrDefaultAsync(m => m.OrderId == id);

            if (order == null)
            {
                return NotFound();
            }

            // Get order items
            var orderItems = await _context.OrderItems
                .Where(oi => oi.OrderId == id)
                .ToListAsync();

            // Load product names
            foreach (var item in orderItems)
            {
                var product = await _context.Products.FindAsync(item.ProductId);
                ViewBag.ProductNames = ViewBag.ProductNames ?? new Dictionary<int, string>();
                ((Dictionary<int, string>)ViewBag.ProductNames)[item.ProductId] = product?.Name ?? "Unknown Product";
            }

            ViewBag.OrderItems = orderItems;
            var history = await _context.OrderStatusChanges.AsNoTracking()
                .Where(change => change.OrderId == id).OrderBy(change => change.Revision).ToListAsync();
            ViewBag.StatusHistory = history;
            var stockMoves = await _context.StockMovements.AsNoTracking().Where(m => m.OrderId == id)
                .OrderBy(m => m.CreatedAtUtc).ThenBy(m => m.StockMovementId).ToListAsync();
            ViewBag.StockMovements = stockMoves;
            ViewBag.Delivery = await _context.OrderDeliveries.AsNoTracking().SingleOrDefaultAsync(d => d.OrderId == id);
            var deliveryHistory = await _context.OrderDeliveryEvents.AsNoTracking().Where(e => e.OrderId == id)
                .OrderByDescending(e => e.Revision).Take(50).ToListAsync();
            ViewBag.DeliveryHistory = deliveryHistory;
            var actorIds = history.Select(change => change.ActorUserId).Concat(order.Creation?.ActorUserId is {} creator ? new[]{creator} : Array.Empty<string>()).Concat(stockMoves.Select(m => m.ActorUserId)).Concat(deliveryHistory.Select(e => e.ActorUserId)).Distinct().ToArray();
            ViewBag.StatusActors = await _context.Users.AsNoTracking().Where(user => actorIds.Contains(user.Id))
                .ToDictionaryAsync(user => user.Id, user => user.UserName ?? "حساب إداري");

            return View(order);
        }

        /// <summary>
        /// Update Order Status (AJAX)
        /// </summary>
        [HttpPost]
        public Task<IActionResult> UpdateStatus(int id, string? status, int? expectedRevision) =>
            ChangeStatus(id, status, expectedRevision, null);

        public sealed record StatusUpdate(
            [Required, StringLength(32)] string Status,
            [Required, Range(0, int.MaxValue)] int? ExpectedRevision,
            [StringLength(500)] string? Reason);

        [HttpPost("/api/v1/admin/orders/{id:int}/status")]
        [ValidateAntiForgeryToken]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public Task<IActionResult> ApiUpdateStatus(int id, [FromBody] StatusUpdate? input) =>
            input is null || !ModelState.IsValid
                ? Task.FromResult<IActionResult>(BadRequest(new { success = false, message = "بيانات التحديث غير صالحة." }))
                : ChangeStatus(id, input.Status, input.ExpectedRevision, input.Reason);

        /// <summary>Admin confirms a transfer arrived (after checking the receipt the customer sent). Safe to repeat.</summary>
        [HttpPost("/api/v1/admin/orders/{id:int}/payment")]
        [ValidateAntiForgeryToken]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ApiPaymentReceived(int id)
        {
            var actor = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(actor)) return Forbid();
            var order = await _context.Orders.AsNoTracking().Where(o => o.OrderId == id)
                .Select(o => new { o.PaymentMethod, o.PaymentReceivedAtUtc, o.Status }).SingleOrDefaultAsync(HttpContext.RequestAborted);
            if (order is null) return NotFound(new { success = false, message = "الطلب غير موجود" });
            if (!PaymentMethods.IsTransfer(order.PaymentMethod) || order.Status == "Cancelled")
                return BadRequest(new { success = false, message = "هذا الطلب ليس تحويلًا بانتظار الدفع." });
            if (order.PaymentReceivedAtUtc is null)
            {
                // Only the first confirmation is stored; a second click changes nothing.
                await _context.Orders.Where(o => o.OrderId == id && o.PaymentReceivedAtUtc == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(o => o.PaymentReceivedAtUtc, DateTime.UtcNow), HttpContext.RequestAborted);
                _logger.LogInformation("Transfer payment for order {OrderId} confirmed by {ActorUserId}", id, actor);
            }
            return Json(new { success = true, message = $"تم تسجيل استلام التحويل للطلب #{id}" });
        }

        private async Task<IActionResult> ChangeStatus(int id, string? status, int? expectedRevision, string? reason)
        {
            var actor = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(actor)) return Forbid();
            try
            {
                var result = await _statusService.ChangeAsync(id, status, expectedRevision, actor, HttpContext.RequestAborted, reason);
                return result switch
                {
                    StatusChangeResult.Changed or StatusChangeResult.Unchanged => Json(new {
                        success = true, message = $"تم حفظ حالة الطلب #{id}", newStatus = status }),
                    StatusChangeResult.Conflict => Conflict(new { success = false,
                        message = "تغيّر الطلب من صفحة أخرى. حدّث الصفحة قبل إعادة المحاولة." }),
                    StatusChangeResult.Missing => NotFound(new { success = false, message = "الطلب غير موجود" }),
                    StatusChangeResult.RequiresDeliveryOperation => BadRequest(new { success = false, message = "سجّل جهة التوصيل وتابع الشحنة أو الراجع من تفاصيل الطلب مع حفظ السجل." }),
                    StatusChangeResult.RequiresFilling => BadRequest(new { success = false, message = "سجّل التعبئة وصرف الكمية من تفاصيل الطلب قبل الشحن أو الإكمال." }),
                    StatusChangeResult.RequiresCancellationReason => BadRequest(new { success = false, message = "افتح تفاصيل الطلب لإلغائه مع السبب وتحرير الحجز." }),
                    StatusChangeResult.RequiresPayment => BadRequest(new { success = false, message = "سجّل استلام التحويل أولًا قبل تجهيز الطلب." }),
                    StatusChangeResult.ClosedStockOrder => BadRequest(new { success = false, message = "هذا الطلب ملغي؛ لا تعاد فتح حركات مخزونه." }),
                    _ => BadRequest(new { success = false, message = "بيانات التحديث غير صالحة. حدّث الصفحة وأعد المحاولة." })
                };
            }
            catch (DbUpdateException)
            {
                _logger.LogError("Order status save failed for order {OrderId}", id);
                return StatusCode(500, new { success = false, message = "تعذر حفظ الحالة. حدّث الصفحة للتحقق قبل إعادة المحاولة." });
            }
        }

        /// <summary>
        /// Delete Order
        /// </summary>
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var order = await _context.Orders.FindAsync(id);
            if (order != null)
            {
                if (await _context.OrderStatusChanges.AnyAsync(change => change.OrderId == id) ||
                    await _context.StockMovements.AnyAsync(move => move.OrderId == id) ||
                    await _context.OrderDeliveries.AnyAsync(d => d.OrderId == id) ||
                    await _context.OrderCreations.AnyAsync(c=>c.OrderId==id))
                {
                    TempData["OrderError"] = "هذا الطلب لديه سجل تغييرات محفوظ؛ استخدم الإلغاء بدلاً من حذف تاريخه.";
                    return RedirectToAction(nameof(Index));
                }
                // Delete order items first
                var orderItems = await _context.OrderItems.Where(oi => oi.OrderId == id).ToListAsync();
                _context.OrderItems.RemoveRange(orderItems);

                // Delete order
                _context.Orders.Remove(order);
                try { await _context.SaveChangesAsync(); }
                catch (DbUpdateException)
                {
                    TempData["OrderError"] = "تعذر حذف الطلب؛ قد يكون تغيّر من صفحة أخرى. حدّث الصفحة.";
                    return RedirectToAction(nameof(Index));
                }

                TempData["SuccessMessage"] = "تم حذف الطلب بنجاح";
            }

            return RedirectToAction(nameof(Index));
        }

        /// <summary>
        /// Export Orders to Excel (.xlsx) using ClosedXML
        /// </summary>
        public async Task<IActionResult> ExportToExcel(string status = "all", string search = "", string source = "all")
        {
            if (!ModelState.IsValid || !OrderListFilter.TryCreate(status, search, out var filter, source))
                return BadRequest("بيانات البحث غير صالحة.");
            // Export every matching row, not just the current screen page.
            var orders = await new OrderListQuery(_context).Ordered(filter).ToListAsync(HttpContext.RequestAborted);

            return File(_excelService.ExportOrders(orders),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"Orkideya_Orders_{DateTime.UtcNow:yyyyMMdd_HHmmss}.xlsx");
        }
    }
}
