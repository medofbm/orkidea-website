using Orkideya.Models;

namespace Orkideya.Application.Orders;

/// <summary>Payment choices. Orders store the Arabic label in Order.PaymentMethod, as before.</summary>
public static class PaymentMethods
{
    public const string Cash = "cod";
    public const string CashLabel = "الدفع عند الاستلام";

    /// <summary>The transfer methods the store supports, in display order. Accounts come from PaymentAccount rows.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> Kinds =
        [("lypay", "تحويل LYPay"), ("onepay", "تحويل OnePay"), ("bank", "تحويل مصرفي")];

    public sealed record Transfer(string Key, string Label, string Holder, string Account, string? Note);

    /// <summary>Transfers offered to customers: enabled methods with an account number.</summary>
    public static IReadOnlyList<Transfer> Transfers(IEnumerable<PaymentAccount>? accounts)
    {
        var byMethod = (accounts ?? []).ToDictionary(account => account.Method);
        return Kinds.Select(kind => byMethod.TryGetValue(kind.Key, out var a) && a.IsEnabled && !string.IsNullOrWhiteSpace(a.Account)
                ? new Transfer(kind.Key, kind.Label, a.Holder.Trim(), a.Account.Trim(), string.IsNullOrWhiteSpace(a.Note) ? null : a.Note.Trim())
                : null)
            .OfType<Transfer>().ToList();
    }

    /// <summary>Label to store for the customer's choice; null when the choice is not offered.</summary>
    public static string? Label(IEnumerable<PaymentAccount>? accounts, string? key) =>
        string.IsNullOrEmpty(key) || key == Cash ? CashLabel : Transfers(accounts).FirstOrDefault(t => t.Key == key)?.Label;

    /// <summary>The transfer an order was placed with, if it is a transfer that is still offered.</summary>
    public static Transfer? ForLabel(IEnumerable<PaymentAccount>? accounts, string? label) => Transfers(accounts).FirstOrDefault(t => t.Label == label);

    public static bool IsTransfer(string? label) => Kinds.Any(kind => kind.Label == label);
}
