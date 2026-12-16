using Orkideya.Application.Orders;
using Orkideya.Controllers;
using Orkideya.Models;

static class PaymentMethodsRegression
{
    public static void Run(Action<bool, string> check)
    {
        PaymentAccount Row(string method, bool enabled, string account) =>
            new() { Method = method, IsEnabled = enabled, Holder = " Synthetic Holder ", Account = account, Note = "  " };
        var none = Array.Empty<PaymentAccount>();
        var accounts = new[] { Row("bank", true, "  Synthetic 123  "), Row("onepay", false, "Synthetic 456"), Row("lypay", true, " ") };
        check(PaymentMethods.Transfers(none).Count == 0 && PaymentMethods.Transfers(null).Count == 0, "No transfer method is offered until the owner sets one");
        check(PaymentMethods.Transfers(accounts).Select(t => t.Key).SequenceEqual(["bank"]), "Only enabled methods with an account number are offered");
        check(PaymentMethods.Label(none, null) == PaymentMethods.CashLabel && PaymentMethods.Label(none, "cod") == PaymentMethods.CashLabel, "Cash on delivery is the default");
        check(PaymentMethods.Label(accounts, "onepay") is null && PaymentMethods.Label(accounts, "other") is null, "A disabled or unknown transfer is refused");
        check(PaymentMethods.Label(accounts, "bank") == "تحويل مصرفي" && PaymentMethods.IsTransfer("تحويل مصرفي"), "An offered transfer is stored by its label");
        var bank = PaymentMethods.ForLabel(accounts, "تحويل مصرفي");
        check(bank is { Holder: "Synthetic Holder", Account: "Synthetic 123", Note: null }, "Receipt shows trimmed details and hides an empty note");
        check(!PaymentMethods.IsTransfer(PaymentMethods.CashLabel) && !PaymentMethods.IsTransfer(null), "Cash orders are not transfers");
        check(AdminPaymentAccountsController.Validate(new("lypay", true, "", "123", null)) is not null &&
            AdminPaymentAccountsController.Validate(new("paypal", false, null, null, null)) is not null &&
            AdminPaymentAccountsController.Validate(new("lypay", true, "Synthetic", "123", "سطر\nثاني")) is null, "Admin input is checked before saving");
    }
}
