using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Orkideya.Data;
using Orkideya.Models;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orkideya.Application.Orders;

public sealed record PlacedOrder(Order Order, bool IsNew);
public sealed class CheckoutConflictException : Exception { }
public sealed class ShippingQuoteExpiredException : ArgumentException { }

public sealed class OrderService(ApplicationDbContext context)
{
    public static string RequestHash(CheckoutInput input) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
        {
            input.FirstName.Trim(), input.LastName.Trim(), input.WhatsAppNumber.Trim(),
            input.ShippingAddress.Trim(), input.CarrierDestination is { Length: > 0 } destination ? "Sabil:" + destination : input.ShippingRateId.ToString(CultureInfo.InvariantCulture)
        // Cash keeps the original hash shape, so a cash retry across this release still matches its order.
        }.Concat(input.PaymentMethod is { Length: > 0 } method && method != PaymentMethods.Cash ? new[] { method } : Array.Empty<string>()).ToArray()))));

    public async Task<Order?> FindAsync(Guid token, string requestHash, CancellationToken cancellationToken = default)
    {
        var existing = await context.Orders.AsNoTracking().Include(o => o.Creation).Include(o => o.ShippingQuote)
            .SingleOrDefaultAsync(order => order.CheckoutToken == token, cancellationToken);
        if (existing != null && existing.CheckoutRequestHash != requestHash) throw new CheckoutConflictException();
        return existing;
    }

    public async Task<PlacedOrder> PlaceAsync(Order order, CancellationToken cancellationToken = default)
    {
        if (order.CheckoutToken is null || order.CheckoutToken == Guid.Empty ||
            order.CheckoutRequestHash?.Length != 64 || order.Items.Count == 0 || order.ShippingCost < 0 ||
            order.Items.Any(item => item.Quantity is < 1 or > 99 || item.UnitPrice <= 0 ||
                decimal.Round(item.UnitPrice, 2) != item.UnitPrice) ||
            order.TotalAmount != order.Items.Sum(item => item.UnitPrice * item.Quantity) + order.ShippingCost)
            throw new ArgumentException("Order aggregate is invalid.", nameof(order));
        // A free-delivery promotion records the normal fee beside a charged fee of 0, website orders only.
        if (order.OriginalShippingCost is { } original && (original <= 0 || decimal.Round(original, 2) != original ||
            order.ShippingCost != 0 || order.Creation?.Source is not (null or OrderSources.Website)))
            throw new ArgumentException("Invalid promotion shipping snapshot.", nameof(order));

        if (order.Items.Any(item => item.StockAccountId is not null &&
            (item.StockAccountId != item.ProductId || item.StockUnitsPerItem is null or <= 0 or > 1000000 ||
             decimal.Round(item.StockUnitsPerItem.Value, 3) != item.StockUnitsPerItem ||
             item.StockUnit is not ("ml" or "piece") || item.StockUnit == "piece" && decimal.Truncate(item.StockUnitsPerItem.Value) != item.StockUnitsPerItem)))
            throw new ArgumentException("Invalid stock snapshot.", nameof(order));
        if (order.Items.Any(item => item.StockAccountId is not null) && order.Items.Any(item => item.StockAccountId is null))
            throw new ArgumentException("Partially tracked orders require full stock configuration.", nameof(order));
        if (order.Creation is { } creation && (creation.Source is not (OrderSources.Website or OrderSources.Facebook) ||
            creation.Source == OrderSources.Website && creation.ActorUserId is not null ||
            creation.Source == OrderSources.Facebook && (string.IsNullOrWhiteSpace(creation.ActorUserId) || creation.ActorUserId.Length > 450) ||
            creation.OrderId != 0 && creation.OrderId != order.OrderId))
            throw new ArgumentException("Invalid creation provenance.", nameof(order));
        order.StockState = order.Items.All(item => item.StockAccountId is not null) ? "AwaitingConfirmation" : "Untracked";
        var existing = await FindAsync(order.CheckoutToken.Value, order.CheckoutRequestHash, cancellationToken);
        if (existing != null) return new(existing, false);
        if (order.ShippingQuote is { } quote)
        {
            var accepted = DateTimeOffset.UtcNow;
            if (quote.ExpiresAtUtc <= accepted) throw new ShippingQuoteExpiredException();
            static bool Text(string? value,int max) => !string.IsNullOrWhiteSpace(value) && value.Length<=max && !value.Any(char.IsControl);
            if (quote.Provider!="Sabil" || quote.Currency!="lyd" || quote.ServiceId is not { Length:24 } ||
                !quote.ServiceId.All(char.IsAsciiHexDigit) || !Text(quote.BranchId,128) || !Text(quote.City,200) || !Text(quote.Area,200) ||
                !Text(quote.OriginRevision,128) || quote.HandoffMode is not ("OfficeDropoff" or "CarrierCollection") ||
                quote.City!=order.City || quote.ShippingFee!=(order.OriginalShippingCost ?? order.ShippingCost) || quote.ShippingFee<0 ||
                decimal.Round(quote.ShippingFee,2)!=quote.ShippingFee || quote.QuotedAtUtc.Offset!=TimeSpan.Zero ||
                quote.ExpiresAtUtc.Offset!=TimeSpan.Zero || quote.QuotedAtUtc>accepted || quote.ExpiresAtUtc<=accepted ||
                quote.ExpiresAtUtc-quote.QuotedAtUtc>TimeSpan.FromMinutes(5) ||
                quote.OrderId!=0 && quote.OrderId!=order.OrderId)
                throw new ArgumentException("Invalid carrier shipping snapshot.",nameof(order));
            quote.AcceptedAtUtc=accepted;
        }
        if (order.Notifications.Count != 0) throw new ArgumentException("Callers must not add notifications; PlaceAsync adds the new-order email row itself.", nameof(order));
        var createdAt = DateTime.UtcNow;
        if (order.Creation is not null) order.Creation.RecordedAtUtc = createdAt;
        // Website orders get one owner email (sent by NewOrderEmailService). Saved in the same transaction, so a
        // failed order leaves no row and a saved order is never missed. Facebook orders are typed by the owner: no email.
        if (order.Creation?.Source is null or OrderSources.Website)
            order.Notifications.Add(new OrderNotification { CreatedAtUtc = createdAt, NextAttemptAtUtc = createdAt });
        context.Orders.Add(order);
        try
        {
            // One aggregate and one SaveChanges: EF's transaction includes the order and every item.
            await context.SaveChangesAsync(cancellationToken);
            return new(order, true);
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // A concurrent request may have committed this token first. Return that order instead.
            foreach (var item in order.Items.ToArray()) context.Entry(item).State = EntityState.Detached;
            if (order.Creation is not null) context.Entry(order.Creation).State = EntityState.Detached;
            if (order.ShippingQuote is not null) context.Entry(order.ShippingQuote).State = EntityState.Detached;
            context.Entry(order).State = EntityState.Detached;
            existing = await FindAsync(order.CheckoutToken.Value, order.CheckoutRequestHash, cancellationToken);
            if (existing == null) throw;
            return new(existing, false);
        }
    }
}
