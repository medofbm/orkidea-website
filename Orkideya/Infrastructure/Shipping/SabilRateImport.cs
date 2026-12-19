using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orkideya.Application.Shipping;
using Orkideya.Data;
using Orkideya.Models;

namespace Orkideya.Infrastructure.Shipping;

public sealed record SabilRateRow(string City, string Area, decimal Price);
/// <summary>An area Sabil did not price: Reason is the read state, or UnsupportedQuote when the invoice shape was not accepted.</summary>
public sealed record SabilQuoteFailure(string City, string Area, string Reason);
public sealed record SabilRatePlan(IReadOnlyList<SabilRateRow> Rows, int Cities, int Areas, int Conflicts, int SkippedNoRate,
    int SkippedPickup = 0, decimal Surcharge = 0m, int QuoteFailed = 0, IReadOnlyList<SabilQuoteFailure>? Failures = null);
public sealed record SabilRatePlanResult(CarrierReadState State, SabilRatePlan? Plan)
{
    public bool Succeeded => State == CarrierReadState.Success && Plan is not null;
}

/// <summary>Validation of the admin-chosen surcharge (LYD added to every imported rate): 0 to 100, at most 2 decimals.</summary>
public static class SabilSurcharge
{
    public const decimal Max = 100m;

    public static bool IsValid(decimal value) => value >= 0m && value <= Max && decimal.Round(value, 2) == value;

    /// <summary>Empty or missing means 0. Invariant culture, plain decimal text only.</summary>
    public static bool TryParse(string? raw, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        return decimal.TryParse(raw.Trim(), System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out value) && IsValid(value);
    }
}

/// <summary>
/// Builds a delivery-price plan: areas come from the Sabil account catalogue, and with a quote gateway each area's
/// price is Sabil's own calculation from our origin (men's service). The catalogue deliveryRate alone is only the
/// destination branch's local fee and misses the inter-city leg (Tukra showed 5 instead of 35).
/// Failures carry the sanitized read state, never provider text.
/// </summary>
public static class SabilRatePlanner
{
    public const int PageSize = 100;
    public const int MaxPages = 30;
    public const string Country = "lby";
    public const string Currency = "lyd";
    public const string MenService = "توصيل رجالي";
    public const decimal SampleAmount = 25m; // one ordinary item; the fee does not depend on it for receiver payment
    public const int QuoteParallelism = 8;
    public const int QuoteAttempts = 4;
    public static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1); // tests set zero

    /// <summary>True for office-pickup pseudo-areas (name contains استلام / إستلام; hamza forms are normalised).</summary>
    public static bool IsPickupArea(string name) =>
        name.Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا').Contains("استلام", StringComparison.Ordinal);

    public static async Task<SabilRatePlanResult> BuildAsync(ICarrierReadGateway gateway, decimal surcharge = 0m, CancellationToken ct = default,
        ICarrierQuoteGateway? quotes = null)
    {
        if (!SabilSurcharge.IsValid(surcharge)) throw new ArgumentOutOfRangeException(nameof(surcharge));
        var prices = new Dictionary<(string City, string Area), (decimal Price, bool Conflict)>();
        var skipped = 0;
        var skippedPickup = 0;
        var offset = 0;
        for (var page = 0; ; page++)
        {
            // Hitting the cap with full pages means the catalogue may be incomplete: refuse rather than apply a partial list.
            if (page >= MaxPages) return new(CarrierReadState.InvalidResponse, null);
            var read = await gateway.ListBranchesAsync(offset, PageSize, ct);
            if (read.State != CarrierReadState.Success) return new(read.State, null);
            if (read.Data is not { } data || !SabilCatalogue.TryReadBranches(data, out var parsed) || parsed is null)
                return new(CarrierReadState.InvalidResponse, null);

            foreach (var branch in parsed.Branches)
            {
                if (branch.Country != Country || branch.Currency != Currency) continue;
                var city = branch.City.Trim();
                foreach (var area in branch.Areas)
                {
                    var name = area.Name.Trim();
                    if (city.Length == 0 || name.Length == 0) { skipped++; continue; }
                    // Office pickup is not home delivery, and a zero or negative rate is not a usable price.
                    if (IsPickupArea(name)) { skippedPickup++; continue; }
                    if (area.DeliveryRate is not { } rate) { skipped++; continue; }
                    if (rate <= 0m) { skippedPickup++; continue; }
                    var price = Math.Ceiling(rate * 100m) / 100m + surcharge; // never round a price down
                    var key = (city, name);
                    if (!prices.TryGetValue(key, out var existing)) prices[key] = (price, false);
                    else if (existing.Price != price) prices[key] = (Math.Max(existing.Price, price), true);
                }
            }

            if (parsed.Branches.Count < PageSize) break;
            offset += parsed.Branches.Count;
        }

        var quoteFailed = 0;
        var failures = new ConcurrentBag<SabilQuoteFailure>();
        if (quotes is not null)
        {
            var services = await gateway.ListServicePackagesAsync(ct);
            if (services.State != CarrierReadState.Success) return new(services.State, null);
            if (MenServiceId(services.Data!.Value) is not { } serviceId) return new(CarrierReadState.InvalidResponse, null);
            var quoted = new ConcurrentDictionary<(string City, string Area), decimal>();
            CarrierReadState? refused = null;
            await Parallel.ForEachAsync(prices.Keys.ToList(), new ParallelOptions { MaxDegreeOfParallelism = QuoteParallelism, CancellationToken = ct },
                async (key, token) =>
                {
                    CarrierQuoteProduct[] products = [new(SampleAmount, 1)];
                    var read = await quotes.CalculateAsync(new(key.City, key.Area, products, serviceId), token);
                    // Sabil throttles bursts: wait and retry the same area instead of dropping it.
                    for (var attempt = 1; read.State is CarrierReadState.RateLimited or CarrierReadState.Unavailable && attempt < QuoteAttempts; attempt++)
                    {
                        await Task.Delay(RetryDelay * attempt, token);
                        read = await quotes.CalculateAsync(new(key.City, key.Area, products, serviceId), token);
                    }
                    if (read.State == CarrierReadState.Success &&
                        HomeShippingTotal(read.Data!.Value) is { } fee && fee > 0m)
                        quoted[key] = Math.Ceiling(fee * 100m) / 100m + surcharge;
                    else
                    {
                        Interlocked.Increment(ref quoteFailed);
                        failures.Add(new(key.City, key.Area, read.State == CarrierReadState.Success ? "UnsupportedQuote " + Shape(read.Data!.Value) : read.State.ToString()));
                        if (read.State is CarrierReadState.Disabled or CarrierReadState.Misconfigured or CarrierReadState.Unauthorized
                            or CarrierReadState.PermissionDenied) refused = read.State;
                    }
                });
            // A missing permission or switch fails every area: report it instead of an empty or partial plan.
            if (refused is { } state && quoted.IsEmpty) return new(state, null);
            if (quoted.IsEmpty) return new(CarrierReadState.Unavailable, null);
            prices = quoted.ToDictionary(q => q.Key, q => (q.Value, prices[q.Key].Conflict));
        }

        var rows = prices.Select(p => new SabilRateRow(p.Key.City, p.Key.Area, p.Value.Price))
            .OrderBy(r => r.City, StringComparer.Ordinal).ThenBy(r => r.Price).ThenBy(r => r.Area, StringComparer.Ordinal).ToList();
        var plan = new SabilRatePlan(rows, rows.Select(r => r.City).Distinct(StringComparer.Ordinal).Count(), rows.Count,
            prices.Values.Count(p => p.Conflict), skipped, skippedPickup, surcharge, quoteFailed,
            failures.OrderBy(f => f.City, StringComparer.Ordinal).ThenBy(f => f.Area, StringComparer.Ordinal).ToList());
        return new(CarrierReadState.Success, plan);
    }

    /// <summary>
    /// Home-delivery fee of a men's-service quote: the sum of its shipping lines. Sabil splits some areas into a base line
    /// plus an area line (30 + 5, or 25 − 5); the sum matches neighbouring single-line areas (Benghazi 35).
    /// Refuses anything else: not one lyd invoice, a charge or other item type, or a line quantity other than 1.
    /// </summary>
    public static decimal? HomeShippingTotal(JsonElement data)
    {
        if (!SabilQuoteParser.TryRead(data, out var quote) || quote!.Invoices.Count != 1 || quote.Invoices[0].Currency != Currency) return null;
        var items = quote.Invoices[0].Items;
        if (items.Any(i => i.Type is not ("product" or "shipping")) ||
            items.Count(i => i.Type == "product") != 1 || items.Single(i => i.Type == "product") is not { Amount: SampleAmount, Quantity: 1m }) return null;
        var shipping = items.Where(i => i.Type == "shipping").ToList();
        if (shipping.Count is < 1 or > 3 || shipping.Any(i => i.Quantity is not (null or 1m) || decimal.Round(i.Amount, 2) != i.Amount)) return null;
        var total = shipping.Sum(i => i.Amount);
        return total is > 0m and <= 1000m ? total : null;
    }

    /// <summary>Short, non-sensitive shape of a quote the fee policy refused: invoice currency, item types and amounts.</summary>
    public static string Shape(JsonElement data) => !SabilQuoteParser.TryRead(data, out var quote) ? "[unreadable]" :
        "[" + string.Join(" / ", quote!.Invoices.Select(i => i.Currency + ": " + string.Join(", ", i.Items.Where(x => x.Type != "product")
            .Select(x => x.Type + " " + x.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                (x.Quantity is { } q && q != 1m ? " x" + q.ToString(System.Globalization.CultureInfo.InvariantCulture) : ""))))) + "]";

    /// <summary>The unique lyd «توصيل رجالي» service id from the account's service list, else null.</summary>
    public static string? MenServiceId(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return null;
        var ids = results.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object &&
                r.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == MenService &&
                r.TryGetProperty("currency", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() == Currency &&
                r.TryGetProperty("_id", out var id) && id.ValueKind == JsonValueKind.String)
            .Select(r => r.GetProperty("_id").GetString()!).Where(id => id.Length == 24 && id.All(char.IsAsciiHexDigit)).ToList();
        return ids.Count == 1 ? ids[0] : null;
    }
}

public sealed class SabilRateImport(ICarrierReadGateway gateway, ApplicationDbContext db, ICarrierQuoteGateway quotes)
{
    // The admin previews, then approves within minutes: approval reuses the preview instead of quoting every area again
    // (the whole request must finish inside the 60 s proxy limit). One shop, one admin page: a single slot is enough.
    private static (decimal Surcharge, DateTime AtUtc, SabilRatePlan Plan)? lastPreview;
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(10);

    public async Task<SabilRatePlanResult> PlanAsync(decimal surcharge = 0m, CancellationToken ct = default, bool reusePreview = false)
    {
        if (reusePreview && lastPreview is { } last && last.Surcharge == surcharge && DateTime.UtcNow - last.AtUtc < PreviewLifetime)
            return new(CarrierReadState.Success, last.Plan);
        var result = await SabilRatePlanner.BuildAsync(gateway, surcharge, ct, quotes);
        if (result.Succeeded) lastPreview = (surcharge, DateTime.UtcNow, result.Plan!);
        return result;
    }

    /// <summary>Replaces every ShippingRates row with the plan in one transaction. An empty plan is refused.</summary>
    public async Task<bool> ApplyAsync(SabilRatePlan plan, CancellationToken ct = default)
    {
        if (plan.Rows.Count == 0) return false;
        // The app enables SQL retry-on-failure, which only allows a manual transaction inside its execution strategy.
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear(); // a retry starts from a clean slate
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            db.ShippingRates.RemoveRange(await db.ShippingRates.ToListAsync(ct));
            db.ShippingRates.AddRange(plan.Rows.Select(row => new ShippingRate
            {
                CityName = row.City + DeliveryRateGroups.AreaSeparator + row.Area,
                Region = row.City,
                Price = row.Price,
                DeliveryDuration = ""
            }));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        });
        return true;
    }
}

public sealed record DeliveryArea(string Area, decimal Price);
public sealed record DeliveryGroup(string City, decimal MinPrice, decimal MaxPrice, IReadOnlyList<DeliveryArea> Areas);

/// <summary>Pure grouping of stored shipping rates by Region for customer display.</summary>
public static class DeliveryRateGroups
{
    public const string AreaSeparator = " — ";

    /// <summary>The area label of a stored rate: CityName without its leading "Region — " when present.</summary>
    public static string AreaLabel(string region, string cityName)
    {
        var prefix = region + AreaSeparator;
        return region.Length > 0 && cityName.StartsWith(prefix, StringComparison.Ordinal) && cityName.Length > prefix.Length
            ? cityName[prefix.Length..] : cityName;
    }

    public static IReadOnlyList<DeliveryGroup> Build(IEnumerable<(string Region, string CityName, decimal Price)> rates) =>
        rates.GroupBy(r => r.Region, StringComparer.Ordinal)
            .Select(g =>
            {
                var areas = g.Select(r => new DeliveryArea(AreaLabel(r.Region, r.CityName), r.Price))
                    .OrderBy(a => a.Price).ThenBy(a => a.Area, StringComparer.Ordinal).ToList();
                return new DeliveryGroup(g.Key, areas.Min(a => a.Price), areas.Max(a => a.Price), areas);
            })
            .OrderBy(g => g.MinPrice).ThenBy(g => g.City, StringComparer.Ordinal).ToList();
}
