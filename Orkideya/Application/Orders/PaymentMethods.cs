namespace Orkideya.Application.Orders;

/// <summary>Transfer account details shown to the customer, set by the owner on the server (Payment__LyPay etc.). Empty hides the method.</summary>
public sealed class PaymentOptions
{
    public string LyPay { get; set; } = "";
    public string OnePay { get; set; } = "";
    public string Bank { get; set; } = "";
}

/// <summary>Payment choices. Orders store the Arabic label in Order.PaymentMethod, as before.</summary>
public static class PaymentMethods
{
    public const string Cash = "cod";
    public const string CashLabel = "الدفع عند الاستلام";

    public sealed record Transfer(string Key, string Label, string Details);

    public static IReadOnlyList<Transfer> Transfers(PaymentOptions? options) => options is null ? [] :
        new[] { new Transfer("lypay", "تحويل LYPay", options.LyPay), new Transfer("onepay", "تحويل OnePay", options.OnePay),
            new Transfer("bank", "تحويل مصرفي", options.Bank) }
        .Where(transfer => !string.IsNullOrWhiteSpace(transfer.Details))
        .Select(transfer => transfer with { Details = transfer.Details.Trim() }).ToList();

    /// <summary>Label to store for the customer's choice; null when the choice is not offered.</summary>
    public static string? Label(PaymentOptions? options, string? key) =>
        string.IsNullOrEmpty(key) || key == Cash ? CashLabel : Transfers(options).FirstOrDefault(t => t.Key == key)?.Label;

    /// <summary>The transfer an order was placed with, if it is a transfer that is still offered.</summary>
    public static Transfer? ForLabel(PaymentOptions? options, string? label) => Transfers(options).FirstOrDefault(t => t.Label == label);

    public static bool IsTransfer(string? label) => label is "تحويل LYPay" or "تحويل OnePay" or "تحويل مصرفي";
}
