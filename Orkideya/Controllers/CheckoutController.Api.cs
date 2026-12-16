using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Orkideya.Application.Orders;
using Orkideya.Application.Shipping;
using Orkideya.Models;

namespace Orkideya.Controllers;

public sealed record CheckoutReview([Required, StringLength(64, MinimumLength = 64)] string CartRevision, decimal ShippingFee);
public sealed record CheckoutApiOrder([Required] CheckoutInput Input, [Required] CheckoutReview Review);
public sealed record ReceiptReviewInput(int Rating, string? Message, bool AllowName);

public partial class CheckoutController
{
    [HttpGet("/api/v1/checkout")]
    public async Task<IActionResult> ApiCheckout() => CheckoutResponse(await Index());

    [HttpPost("/api/v1/checkout/shipping")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("shipping-preview")]
    public async Task<IActionResult> ApiShipping([FromBody] CheckoutInput input)
    {
        if (input is null) return BadRequest();
        return CheckoutResponse(await PreviewShipping(input));
    }

    [HttpPost("/api/v1/checkout/orders")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("checkout-place")]
    public async Task<IActionResult> ApiOrder([FromBody] CheckoutApiOrder order)
    {
        if (order?.Input is null || order.Review is null ||
            order.Review.CartRevision?.Length != 64 || order.Review.ShippingFee < 0)
            return BadRequest(new { message = "بيانات مراجعة الطلب غير صالحة." });

        var result = await PlaceOrderCore(order.Input, order.Review);
        return result is RedirectToActionResult { ActionName: nameof(Confirmation) }
            ? await ApiReceipt()
            : CheckoutResponse(result);
    }

    /// <summary>Name, phone and address from the signed-in customer's own latest order (never anyone else's). 204 when none.</summary>
    [HttpGet("/api/v1/checkout/prefill")]
    public async Task<IActionResult> ApiPrefill()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId)) return NoContent();
        var last = await _context.Orders.AsNoTracking().Where(order => order.CustomerUserId == userId)
            .OrderByDescending(order => order.OrderDate).ThenByDescending(order => order.OrderId)
            .Select(order => new { order.CustomerName, order.WhatsAppNumber, order.ShippingAddress })
            .FirstOrDefaultAsync(HttpContext.RequestAborted);
        if (last is null) return NoContent();
        // Orders store "first last" in one column; the first word is the first name.
        var name = last.CustomerName.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Ok(new
        {
            firstName = name.Length > 0 ? name[0] : "", lastName = name.Length > 1 ? name[1] : "",
            whatsAppNumber = last.WhatsAppNumber, shippingAddress = last.ShippingAddress
        });
    }

    [HttpGet("/api/v1/checkout/receipt")]
    public async Task<IActionResult> ApiReceipt()
    {
        if (await Confirmation() is not ViewResult { Model: CheckoutReceipt receipt }) return NotFound();
        var notBefore = DateTime.UtcNow - Orkideya.Application.Accounts.PostOrderAccountService.OrderWindow;
        // Offer "create an account" only to guests whose order is not linked yet (token was validated by Confirmation).
        var canCreateAccount = User.Identity?.IsAuthenticated != true && Guid.TryParse(HttpContext.Session.GetString("CompletedCheckoutToken"), out var checkoutToken) &&
            await _context.Orders.AsNoTracking().AnyAsync(order => order.CheckoutToken == checkoutToken && order.CustomerUserId == null &&
                order.OrderDate >= notBefore, HttpContext.RequestAborted);
        return Ok(new
        {
            canCreateAccount,
            receipt.OrderId, CreatedAtUtc = DateTime.SpecifyKind(receipt.CreatedAtUtc, DateTimeKind.Utc), receipt.Quantity, receipt.StatusLabel, receipt.PaymentMethod,
            productsTotal = Money(receipt.ProductsTotal), shippingFee = Money(receipt.ShippingCost),
            originalShippingFee = receipt.OriginalShippingCost is { } original ? Money(original) : null,
            total = Money(receipt.TotalAmount),
            // Account details for a transfer order, so the customer can pay and send the receipt on WhatsApp.
            transfer = PaymentMethods.ForLabel(await PaymentAccounts(), receipt.PaymentMethod) is { } transfer
                ? new { transfer.Label, transfer.Holder, transfer.Account, transfer.Note } : null,
            lines = receipt.Lines.Select(line => new
            {
                productName = line.ProductName, size = line.Size, quantity = line.Quantity,
                unitPrice = Money(line.UnitPrice), subtotal = Money(line.Subtotal)
            })
        });
    }

    /// <summary>
    /// Review of the order shown on the receipt. The order comes from the same session receipt access as
    /// GET /api/v1/checkout/receipt; no order id is ever accepted from the client. Saved hidden for admin approval.
    /// </summary>
    [HttpPost("/api/v1/checkout/receipt/review")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("public-forms")]
    public async Task<IActionResult> ApiReceiptReview([FromBody] ReceiptReviewInput? input)
    {
        var error = ValidateReceiptReview(input, out var message);
        if (error is not null) return BadRequest(new { message = error });

        if (!Guid.TryParse(HttpContext.Session.GetString("CompletedCheckoutToken"), out var token) || token == Guid.Empty)
            return NotFound();
        var order = await _context.Orders.AsNoTracking().Where(row => row.CheckoutToken == token)
            .Select(row => new { row.OrderId, row.CustomerName }).SingleOrDefaultAsync(HttpContext.RequestAborted);
        if (order is null) return NotFound();

        var already = new { message = "قيّمتي هذا الطلب قبل." };
        if (await _context.Reviews.AnyAsync(review => review.OrderId == order.OrderId, HttpContext.RequestAborted))
            return Conflict(already);
        var firstName = ReviewsApiController.FirstWord(order.CustomerName) ?? "";
        _context.Reviews.Add(new Review
        {
            CustomerName = firstName.Length > 60 ? firstName[..60] : firstName, Message = message, Rating = input!.Rating,
            IsVisible = false, Source = "site", AllowName = input.AllowName, OrderId = order.OrderId,
            CreatedAtUtc = DateTime.UtcNow
        });
        try { await _context.SaveChangesAsync(HttpContext.RequestAborted); }
        catch (DbUpdateException)
        {
            // A second request raced past the check above; the unique index on Reviews.OrderId decides.
            _context.ChangeTracker.Clear();
            if (await _context.Reviews.AnyAsync(review => review.OrderId == order.OrderId, HttpContext.RequestAborted))
                return Conflict(already);
            throw;
        }
        return Accepted(new { message = "شكرًا على تقييمك! 💜" });
    }

    public static string? ValidateReceiptReview(ReceiptReviewInput? input, out string message)
    {
        message = input?.Message?.Trim() ?? "";
        if (input is null) return "البيانات ناقصة، حاولي مرة ثانية.";
        if (input.Rating < 1 || input.Rating > 5) return "اختاري تقييم من 1 إلى 5.";
        if (message.Length > 500) return "رأيك طويل شوية، خليه في حدود 500 حرف.";
        return null;
    }

    private IActionResult CheckoutResponse(IActionResult result)
    {
        if (result is RedirectToActionResult { ControllerName: "Cart" })
            return Conflict(new { message = "بعض المنتجات في سلتك لم تعد متاحة. راجعي السلة." });
        if (result is not ViewResult { Model: CheckoutViewModel model }) return result;

        // Every promoted value below comes from DeliveryPromotionRule; the storefront only displays it.
        PromotedFee Promote(decimal fee, string? city, string? region) =>
            DeliveryPromotionRule.Apply(model.Promotion, model.NowUtc, fee, city, region, model.CartTotal);
        PromotedFee? current = null;
        if (model.HomeDestinations is not null)
        {
            if (model.QuotedFee is { } quoted && model.Input.CarrierDestination is { } key &&
                model.HomeDestinations.TryGetValue(key, out var selected))
                current = Promote(quoted, selected.City, null);
        }
        else if (model.ShippingRates.FirstOrDefault(rate => rate.ShippingRateId == model.Input.ShippingRateId) is { } chosen)
            current = Promote(chosen.Price, chosen.CityName, chosen.Region);
        var promotion = model.Promotion;
        var payload = new
        {
            model.Input.CheckoutToken, model.Input.QuoteToken,
            productsTotal = Money(model.CartTotal),
            shippingFee = current is not null ? Money(current.Fee) : null,
            originalShippingFee = current?.OriginalFee is { } originalFee ? Money(originalFee) : null,
            total = current is not null ? Money(model.CartTotal + current.Fee) : null,
            cartRevision = CartRevision(model.CartItems),
            // Transfer choices the owner configured; cash on delivery is always offered.
            transferMethods = model.Transfers.Select(t => new { key = t.Key, label = t.Label }),
            promotion = promotion is null ? null : new
            {
                title = promotion.Title, scope = promotion.Scope,
                endsAtUtc = DateTime.SpecifyKind(promotion.EndsAtUtc, DateTimeKind.Utc),
                minSubtotal = promotion.MinSubtotal is { } min ? Money(min) : null,
                meetsMinimum = DeliveryPromotionRule.MeetsMinimum(promotion, model.CartTotal)
            },
            shippingRates = model.ShippingRates.Select(rate =>
            {
                var promoted = Promote(rate.Price, rate.CityName, rate.Region);
                return new
                {
                    id = rate.ShippingRateId, city = rate.CityName, region = rate.Region,
                    area = Orkideya.Infrastructure.Shipping.DeliveryRateGroups.AreaLabel(rate.Region, rate.CityName),
                    price = Money(promoted.Fee),
                    originalPrice = promoted.OriginalFee is { } original ? Money(original) : null,
                    total = Money(model.CartTotal + promoted.Fee)
                };
            }),
            destinations = model.HomeDestinations?.Select(pair => new
            {
                key = pair.Key, pair.Value.City, pair.Value.Area, pair.Value.Service, pair.Value.IsPickup,
                // Carrier fees are quoted per destination; this flag says the quoted fee will be waived.
                freeDelivery = promotion is not null && DeliveryPromotionRule.Covers(promotion, pair.Value.City, null) &&
                    DeliveryPromotionRule.MeetsMinimum(promotion, model.CartTotal)
            }),
            errors = ModelState.Values.SelectMany(value => value.Errors).Select(error =>
                string.IsNullOrEmpty(error.ErrorMessage) ? "راجع بيانات الطلب وحاول مرة أخرى." : error.ErrorMessage).ToArray()
        };
        return ModelState.IsValid ? Ok(payload) : UnprocessableEntity(payload);
    }

    private static string CartRevision(IEnumerable<CartItem> cart) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(cart.OrderBy(item => item.ProductVariantId)
            .Select(item => new { item.ProductVariantId, item.Quantity, Price = Money(item.Price) }))));

    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
