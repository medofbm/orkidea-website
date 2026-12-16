using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Orkideya.Application.Orders;
using Orkideya.Data;
using Orkideya.Models;

namespace Orkideya.Controllers;

/// <summary>Admin page «طرق الدفع»: the owner sets the LYPay, OnePay and bank accounts customers transfer to.</summary>
[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/v1/admin/payment-accounts")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminPaymentAccountsController(ApplicationDbContext db, ILogger<AdminPaymentAccountsController> logger) : ControllerBase
{
    public sealed record AccountInput(string? Method, bool IsEnabled, string? Holder, string? Account, string? Note);

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct) => Ok(new { methods = View(await db.PaymentAccounts.AsNoTracking().ToListAsync(ct)) });

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Save([FromBody] AccountInput? input, CancellationToken ct)
    {
        var error = Validate(input);
        if (error is not null) return BadRequest(new { error });
        var row = await db.PaymentAccounts.FindAsync([input!.Method], ct);
        if (row is null) db.PaymentAccounts.Add(row = new PaymentAccount { Method = input.Method! });
        row.IsEnabled = input.IsEnabled;
        row.Holder = input.Holder?.Trim() ?? "";
        row.Account = input.Account?.Trim() ?? "";
        row.Note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
        row.UpdatedAtUtc = DateTime.UtcNow;
        var user = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        row.UpdatedBy = user is { Length: > 450 } ? user[..450] : user;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Payment method {Method} updated (enabled: {Enabled})", row.Method, row.IsEnabled);
        return Ok(new { methods = View(await db.PaymentAccounts.AsNoTracking().ToListAsync(ct)) });
    }

    /// <summary>Returns an Arabic error or null.</summary>
    public static string? Validate(AccountInput? input)
    {
        if (input is null || !PaymentMethods.Kinds.Any(kind => kind.Key == input.Method)) return "طريقة الدفع غير معروفة.";
        string holder = input.Holder?.Trim() ?? "", account = input.Account?.Trim() ?? "", note = input.Note?.Trim() ?? "";
        if (holder.Length > 100 || account.Length > 100 || note.Length > 300) return "النص طويل برشا.";
        if (holder.Any(char.IsControl) || account.Any(char.IsControl) || note.Any(c => char.IsControl(c) && c != '\n' && c != '\r'))
            return "فيه حروف غير مسموحة.";
        if (input.IsEnabled && (holder.Length == 0 || account.Length == 0)) return "اكتبي اسم صاحب الحساب ورقم الحساب قبل التفعيل.";
        return null;
    }

    private static object View(List<PaymentAccount> rows) => PaymentMethods.Kinds.Select(kind =>
    {
        var row = rows.FirstOrDefault(r => r.Method == kind.Key);
        return new
        {
            method = kind.Key, label = kind.Label, isEnabled = row?.IsEnabled ?? false, holder = row?.Holder ?? "",
            account = row?.Account ?? "", note = row?.Note ?? "",
            updatedAtUtc = row is null ? (DateTime?)null : DateTime.SpecifyKind(row.UpdatedAtUtc, DateTimeKind.Utc)
        };
    });
}
