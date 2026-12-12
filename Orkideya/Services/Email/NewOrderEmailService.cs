using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Orkideya.Data;
using Orkideya.Models;

namespace Orkideya.Services.Email;

/// <summary>
/// Sends the owner one email per new website order, from the OrderNotifications outbox that OrderService fills.
/// Polls every 30 seconds, claims each row with a lease (safe if two copies run), retries SMTP failures
/// after 1, 5, 15 and 60 minutes, then marks the row Failed. Never logs addresses or customer data.
/// </summary>
public sealed class NewOrderEmailService(IServiceScopeFactory scopes, ILogger<NewOrderEmailService> logger) : BackgroundService
{
    /// <summary>Rows older than this were written for the removed WhatsApp sender; they must never become emails.</summary>
    public static readonly DateTime FeatureStartUtc = new(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("New-order email pass failed ({ErrorType}).", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<SmtpEmailSender>();
        var email = scope.ServiceProvider.GetRequiredService<IOptions<EmailOptions>>().Value;
        var baseUrl = scope.ServiceProvider.GetRequiredService<IOptions<AppOptions>>().Value.PublicBaseUrl.TrimEnd('/');

        var now = DateTime.UtcNow;
        var due = await db.OrderNotifications.AsNoTracking()
            .Where(n => n.CreatedAtUtc >= FeatureStartUtc &&
                ((n.State == NotificationState.Pending && n.NextAttemptAtUtc <= now) ||
                 (n.State == NotificationState.Processing && n.LeaseUntilUtc < now)))
            .OrderBy(n => n.NextAttemptAtUtc).Select(n => n.Id).Take(10).ToListAsync(ct);

        foreach (var id in due)
        {
            now = DateTime.UtcNow;
            var leaseUntil = now + Lease;
            var lease = Guid.NewGuid();
            var claimed = await db.OrderNotifications
                .Where(n => n.Id == id && ((n.State == NotificationState.Pending && n.NextAttemptAtUtc <= now) ||
                    (n.State == NotificationState.Processing && n.LeaseUntilUtc < now)))
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.State, NotificationState.Processing)
                    .SetProperty(n => n.LeaseToken, lease).SetProperty(n => n.LeaseUntilUtc, leaseUntil), ct);
            if (claimed == 0) continue; // another copy took it

            var row = await db.OrderNotifications.SingleAsync(n => n.Id == id, ct);
            if (string.IsNullOrWhiteSpace(email.NewOrderRecipient))
            {
                Finish(row, NotificationState.NeedsReview, "NoRecipient");
            }
            else
            {
                var order = await db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync(o => o.OrderId == row.OrderId, ct);
                var productIds = order.Items.Select(i => i.ProductId).Distinct().ToList();
                var names = await db.Products.AsNoTracking().Where(p => productIds.Contains(p.ProductId))
                    .ToDictionaryAsync(p => p.ProductId, p => p.Name, ct);
                var link = baseUrl.Length == 0 ? "" : $"{baseUrl}/admin/orders/{order.OrderId}";
                try
                {
                    var sent = await sender.SendOrThrowAsync(email.NewOrderRecipient, NewOrderEmail.Subject(order),
                        NewOrderEmail.BuildHtml(order, names, link));
                    if (sent) Finish(row, NotificationState.Accepted, null);
                    else Finish(row, NotificationState.NeedsReview, "SmtpNotConfigured");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    row.Attempts++;
                    var code = $"{ex.GetType().Name}:{SmtpEmailSender.DescribeStatus(ex)}";
                    if (row.Attempts > RetryDelays.Length) Finish(row, NotificationState.Failed, code);
                    else
                    {
                        Finish(row, NotificationState.Pending, code);
                        row.NextAttemptAtUtc = DateTime.UtcNow + RetryDelays[row.Attempts - 1];
                    }
                    logger.LogWarning("New-order email for order {OrderId} failed, attempt {Attempt} ({Code}).", row.OrderId, row.Attempts, row.LastFailureCode);
                }
            }
            await db.SaveChangesAsync(ct);
        }
    }

    private static void Finish(OrderNotification row, string state, string? code)
    {
        row.State = state;
        row.LeaseToken = null;
        row.LeaseUntilUtc = null;
        row.LastFailureCode = code is null ? null : code[..Math.Min(code.Length, 64)];
    }
}
