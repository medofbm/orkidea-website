using Orkideya.Models;
using Orkideya.Services.Email;

static class NewOrderEmailRegression
{
    public static void Run(Action<bool, string> check)
    {
        var order = new Order
        {
            OrderId = 57, CustomerName = "<b>Sara</b>", WhatsAppNumber = "+218910000000",
            ShippingAddress = "Synthetic address", City = "طرابلس", ShippingCost = 0m, OriginalShippingCost = 15m,
            TotalAmount = 105m, Status = "Pending", OrderDate = new DateTime(2026, 12, 12),
            Items =
            {
                new OrderItem { ProductId = 7, Quantity = 1, UnitPrice = 80m, VariantSize = "100 مل" },
                new OrderItem { ProductId = 99, Quantity = 1, UnitPrice = 25m }
            }
        };
        var html = NewOrderEmail.BuildHtml(order, new Dictionary<int, string> { [7] = "زيت اللوز الحلو" }, "https://orkidea.ly/admin/orders/57");
        check(NewOrderEmail.Subject(order) == "طلب جديد #57 - 105 د.ل", "New-order subject has number and total");
        check(html.Contains("#57") && html.Contains("105 د.ل"), "New-order email shows order number and total");
        check(html.Contains("+218910000000"), "New-order email shows the customer phone");
        check(html.Contains("زيت اللوز الحلو (100 مل)") && html.Contains("80 د.ل"), "New-order email lists product, size and line total");
        check(html.Contains("منتج #99"), "Unknown product falls back to its id");
        check(html.Contains("مجاني (بدل 15 د.ل)"), "Free-delivery promotion is shown");
        check(!html.Contains("<b>Sara</b>") && html.Contains("&lt;b&gt;Sara&lt;/b&gt;"), "Customer text is HTML-escaped");
        check(html.Contains("https://orkidea.ly/admin/orders/57"), "New-order email links to the admin order");
        check(!NewOrderEmail.BuildHtml(order, new Dictionary<int, string>(), "").Contains("افتح الطلب"), "No button without a public URL");
    }
}
