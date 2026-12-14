using Orkideya.Application.Orders;
using Orkideya.Models;

static class PaymentMethodsRegression
{
    public static void Run(Action<bool, string> check)
    {
        var none = new PaymentOptions();
        var lyPay = new PaymentOptions { LyPay = "  Synthetic LYPay account  " };
        check(PaymentMethods.Transfers(none).Count == 0 && PaymentMethods.Transfers(null).Count == 0, "No transfer method is offered until the owner sets its details");
        check(PaymentMethods.Label(none, null) == PaymentMethods.CashLabel && PaymentMethods.Label(none, "cod") == PaymentMethods.CashLabel, "Cash on delivery is the default");
        check(PaymentMethods.Label(none, "lypay") is null && PaymentMethods.Label(lyPay, "bank") is null, "An unconfigured or unknown transfer is refused");
        check(PaymentMethods.Label(lyPay, "lypay") == "تحويل LYPay" && PaymentMethods.IsTransfer("تحويل LYPay"), "A configured transfer is stored by its label");
        check(PaymentMethods.ForLabel(lyPay, "تحويل LYPay")?.Details == "Synthetic LYPay account", "Receipt shows the trimmed account details");
        check(!PaymentMethods.IsTransfer(PaymentMethods.CashLabel) && !PaymentMethods.IsTransfer(null), "Cash orders are not transfers");

        var input = new CheckoutInput { FirstName = "A", LastName = "B", WhatsAppNumber = "0910000000", ShippingAddress = "X", ShippingRateId = 1 };
        var cashHash = OrderService.RequestHash(input);
        input.PaymentMethod = "cod";
        check(OrderService.RequestHash(input) == cashHash, "Choosing cash keeps the old request hash");
        input.PaymentMethod = "lypay";
        check(OrderService.RequestHash(input) != cashHash, "A transfer retry cannot reuse a cash order");
    }
}
