using System.Globalization;
using System.Net;
using System.Text;
using Orkideya.Models;

namespace Orkideya.Services.Email;

/// <summary>Owner alert for a new website order: number, items, total and the customer's phone. Arabic RTL.</summary>
public static class NewOrderEmail
{
    public static string Subject(Order order) =>
        $"طلب جديد #{order.OrderId} - {Money(order.TotalAmount)}";

    /// <param name="productNames">Product id to name; a missing id shows as "منتج #id".</param>
    /// <param name="adminOrderUrl">Link to the order in the admin panel, or empty for no button.</param>
    public static string BuildHtml(Order order, IReadOnlyDictionary<int, string> productNames, string adminOrderUrl)
    {
        static string E(string? text) => WebUtility.HtmlEncode(text ?? "");
        var rows = new StringBuilder();
        foreach (var item in order.Items)
        {
            var name = productNames.TryGetValue(item.ProductId, out var known) ? known : $"منتج #{item.ProductId}";
            var size = string.IsNullOrWhiteSpace(item.VariantSize) ? "" : $" ({item.VariantSize})";
            rows.Append($"""<tr><td style="padding:6px 0;">{E(name + size)}</td><td style="padding:6px 8px;text-align:center;">{item.Quantity}</td><td style="padding:6px 0;text-align:left;">{Money(item.UnitPrice * item.Quantity)}</td></tr>""");
        }
        var delivery = order.OriginalShippingCost is { } original
            ? $"مجاني (بدل {Money(original)})"
            : Money(order.ShippingCost);
        var button = string.IsNullOrWhiteSpace(adminOrderUrl) ? "" :
            $"""<p style="text-align:center;margin:20px 0 0;"><a href="{E(adminOrderUrl)}" style="display:inline-block;background:#751D82;color:#ffffff;text-decoration:none;padding:12px 28px;border-radius:8px;font-weight:bold;">افتح الطلب</a></p>""";
        return $"""
<!DOCTYPE html>
<html lang="ar" dir="rtl"><head><meta charset="utf-8"></head>
<body style="margin:0;padding:0;background:#F6F0EA;font-family:Tahoma,Arial,sans-serif;direction:rtl;text-align:right;">
<div style="max-width:560px;margin:24px auto;background:#ffffff;border-radius:12px;overflow:hidden;">
<div style="background:#4E1258;color:#ffffff;padding:20px 24px;font-size:20px;font-weight:bold;">طلب جديد #{order.OrderId}</div>
<div style="padding:24px;color:#2A1530;font-size:15px;line-height:1.8;">
<p style="margin:0 0 4px;"><b>الزبون:</b> {E(order.CustomerName)}</p>
<p style="margin:0 0 4px;"><b>الهاتف:</b> <span dir="ltr">{E(order.WhatsAppNumber)}</span></p>
<p style="margin:0 0 16px;"><b>المدينة:</b> {E(order.City)}</p>
<table style="width:100%;border-collapse:collapse;border-top:1px solid #E5D9E8;border-bottom:1px solid #E5D9E8;">
<tr style="color:#6B5A72;font-size:13px;"><td style="padding:6px 0;">المنتج</td><td style="padding:6px 8px;text-align:center;">الكمية</td><td style="padding:6px 0;text-align:left;">المبلغ</td></tr>
{rows}
</table>
<p style="margin:12px 0 4px;"><b>التوصيل:</b> {delivery}</p>
<p style="margin:0 0 4px;"><b>الدفع:</b> {E(order.PaymentMethod ?? "الدفع عند الاستلام")}</p>
<p style="margin:0;font-size:18px;"><b>الإجمالي:</b> {Money(order.TotalAmount)}</p>
{button}
</div></div></body></html>
""";
    }

    private static string Money(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture) + " د.ل";
}
