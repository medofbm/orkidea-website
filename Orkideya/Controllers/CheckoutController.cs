using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Orkideya.Application.Cart;
using Orkideya.Application.Inventory;
using Orkideya.Application.Shipping;
using Orkideya.Infrastructure.Shipping;
using Microsoft.AspNetCore.RateLimiting;
using Orkideya.Application.Orders;
using Orkideya.Data;
using Orkideya.Models;
using Orkideya.Services;
using System.Security.Claims;
using System.Text.Json;

namespace Orkideya.Controllers;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public partial class CheckoutController : Controller
{
    private readonly ApplicationDbContext _context;
    private readonly OrderService _orders;
    private readonly SabilCheckoutQuotes? _quotes;
    private readonly DeliveryPromotionService _promotions;
    public CheckoutController(ApplicationDbContext context, OrderService orders, SabilCheckoutQuotes? quotes = null,
        DeliveryPromotionService? promotions = null)
    {
        _context = context;
        _orders = orders;
        _quotes = quotes;
        _promotions = promotions ?? new DeliveryPromotionService(context);
    }

    public async Task<IActionResult> Index()
    {
        var cart = GetCart();
        if (!IsValidCart(cart)) return InvalidCart();
        var variants = await LoadVariants(cart);
        if (!RefreshPrices(cart, variants, out _)) return InvalidCart();
        HttpContext.Session.SetString("Cart", JsonSerializer.Serialize(cart));
        var token = HttpContext.Session.GetString("CheckoutToken");
        if (!Guid.TryParse(token, out var checkoutToken) || checkoutToken == Guid.Empty || token == HttpContext.Session.GetString("CompletedCheckoutToken"))
        {
            checkoutToken = Guid.NewGuid();
            HttpContext.Session.SetString("CheckoutToken", checkoutToken.ToString("D"));
        }
        return View(await BuildViewModel(cart, new CheckoutInput { CheckoutToken = checkoutToken }));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("shipping-preview")]
    public async Task<IActionResult> PreviewShipping([Bind(Prefix = "Input")] CheckoutInput input)
    {
        if (_quotes?.CheckoutEnabled != true) return NotFound();
        if (input.CheckoutToken is not { } token || token == Guid.Empty ||
            HttpContext.Session.GetString("CheckoutToken") != token.ToString("D") ||
            HttpContext.Session.GetString("CompletedCheckoutToken") == token.ToString("D")) return BadRequest();

        var cart = GetCart();
        if (!IsValidCart(cart) || !RefreshPrices(cart, await LoadVariants(cart), out _)) return InvalidCart();
        HttpContext.Session.SetString("Cart", JsonSerializer.Serialize(cart));
        ModelState.Clear();
        input.QuoteToken = null;
        decimal? fee = null;
        if (input.CarrierDestination is { Length: > 0 and <= 128 } key &&
            _quotes.HomeDestinations.TryGetValue(key, out var destination))
        {
            var quote = await _quotes.PrepareAsync(token, destination, QuoteLines(cart), HttpContext.RequestAborted);
            input.QuoteToken = quote.Token;
            fee = quote.ShippingFee;
        }
        if (fee is null) ModelState.AddModelError("", "تعذر حساب التوصيل. اختر منطقة متاحة وحاول مرة أخرى.");
        var model = await BuildViewModel(cart, input);
        model.QuotedFee = fee;
        return View("Index", model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("checkout-place")]
    public Task<IActionResult> PlaceOrder([Bind(Prefix = "Input")] CheckoutInput input) =>
        PlaceOrderCore(input, null);

    private async Task<IActionResult> PlaceOrderCore(CheckoutInput input, CheckoutReview? review)
    {
        if (input.CheckoutToken is null || input.CheckoutToken == Guid.Empty ||
            HttpContext.Session.GetString("CheckoutToken") != input.CheckoutToken.Value.ToString("D"))
            return BadRequest("انتهت صلاحية تأكيد الطلب. افتح صفحة إتمام الطلب من جديد.");
        if (_quotes?.CheckoutEnabled == true && input.CarrierDestination is { Length: > 0 and <= 128 } selected &&
            _quotes.HomeDestinations.TryGetValue(selected, out var destination) && destination.IsPickup)
            input.ShippingAddress = "استلام من مكتب درب السبيل";
        else if (string.IsNullOrWhiteSpace(input.ShippingAddress) &&
            !(ModelState.TryGetValue("Input.ShippingAddress", out var addressState) && addressState.Errors.Count > 0))
            ModelState.AddModelError("Input.ShippingAddress", "الرجاء إدخال عنوان الشحن");
        var paymentLabel = PaymentMethods.Label(await PaymentAccounts(), input.PaymentMethod);
        if (paymentLabel is null) ModelState.AddModelError("Input.PaymentMethod", "طريقة الدفع هذه غير متاحة حاليًا. اختاري طريقة أخرى.");
        var requestHash = ModelState.IsValid ? OrderService.RequestHash(input) : null;
        if (requestHash != null)
        {
            try
            {
                var existing = await _orders.FindAsync(input.CheckoutToken.Value, requestHash, HttpContext.RequestAborted);
                if (existing != null)
                {
                    MarkCheckoutComplete(input.CheckoutToken.Value);
                    return RedirectToAction(nameof(Confirmation));
                }
            }
            catch (CheckoutConflictException) { return Conflict("تم استعمال هذا التأكيد لطلب مختلف. افتح صفحة إتمام الطلب من جديد."); }
        }
        var cart = GetCart();
        if (!IsValidCart(cart)) return InvalidCart();
        var variants = await LoadVariants(cart);
        if (!RefreshPrices(cart, variants, out var priceChanged)) return InvalidCart();
        // Update the session before returning a price-change warning so the user can
        // review the new total and explicitly submit again.
        HttpContext.Session.SetString("Cart", JsonSerializer.Serialize(cart));
        if (priceChanged)
            ModelState.AddModelError("", "تغير سعر أحد المنتجات. راجع الإجمالي الجديد ثم أكد الطلب مرة أخرى.");

        OrderShippingQuote? snapshot = null;
        ShippingRate? rate = null;
        if (_quotes?.CheckoutEnabled == true || !string.IsNullOrEmpty(input.CarrierDestination))
        {
            snapshot = ReadCurrentQuote(input, cart);
            if (snapshot is null)
            {
                input.QuoteToken = null;
                ModelState.Remove("Input.QuoteToken");
                ModelState.AddModelError("", "راجع تكلفة التوصيل واحسبها من جديد قبل التأكيد.");
            }
        }
        else
        {
            rate = await _context.ShippingRates.AsNoTracking()
                .SingleOrDefaultAsync(rate => rate.ShippingRateId == input.ShippingRateId);
            if (rate == null || rate.Price < 0 || string.IsNullOrWhiteSpace(rate.CityName))
                ModelState.AddModelError("Input.ShippingRateId", "مدينة التوصيل غير متاحة. اختر مدينة من القائمة.");
        }
        if (!ModelState.IsValid)
            return View("Index", await BuildViewModel(cart, input));

        // Free-delivery promotion: decided here on the server, from the server cart and the server fee.
        var subtotal = cart.Sum(item => item.SubTotal);
        var charged = DeliveryPromotionRule.Apply(await _promotions.GetAsync(HttpContext.RequestAborted), DateTime.UtcNow,
            snapshot?.ShippingFee ?? rate!.Price, snapshot?.City ?? rate!.CityName, snapshot is null ? rate!.Region : null, subtotal);
        if (review is not null && (review.CartRevision != CartRevision(cart) ||
            review.ShippingFee != charged.Fee))
        {
            ModelState.AddModelError("", "تغيرت السلة أو تكلفة التوصيل. راجع الإجمالي ثم أكد الطلب مرة أخرى.");
            return View("Index", await BuildViewModel(cart, input));
        }

        var productIds = variants.Values.Select(v => v.ProductId).Distinct().ToArray();
        var stock = await _context.StockAccounts.AsNoTracking().Where(s => productIds.Contains(s.ProductId))
            .ToDictionaryAsync(s => s.ProductId);
        if (variants.Values.Any(v => !VariantOrderability.IsOrderable(stock.ContainsKey(v.ProductId), v.StockUnitsPerItem)))
        {
            ModelState.AddModelError("", "أحد الأحجام في سلتك غير متاح للطلب حالياً. احذفيه من السلة وكملي.");
            return View("Index", await BuildViewModel(cart, input));
        }
        if (stock.Count > 0 && variants.Values.Any(v => !stock.ContainsKey(v.ProductId)))
        {
            ModelState.AddModelError("", "تعذر تأكيد بيانات أحد الأحجام. راجع السلة أو تواصل معنا.");
            return View("Index", await BuildViewModel(cart, input));
        }

        var order = new Order
        {
            CustomerName = $"{input.FirstName.Trim()} {input.LastName.Trim()}",
            WhatsAppNumber = input.WhatsAppNumber.Trim(),
            ShippingAddress = input.ShippingAddress.Trim(),
            City = snapshot?.City ?? rate!.CityName,
            ShippingQuote = snapshot,
            ShippingCost = charged.Fee,
            OriginalShippingCost = charged.OriginalFee,
            TotalAmount = subtotal + charged.Fee,
            OrderDate = DateTime.UtcNow,
            PaymentMethod = paymentLabel,
            // Only a signed-in customer's own orders are linked to the account; guest orders stay null.
            CustomerUserId = User.Identity?.IsAuthenticated == true ? User.FindFirstValue(ClaimTypes.NameIdentifier) : null,
            Status = "Pending",
            Creation = new OrderCreation { Source = OrderSources.Website }
        };
        order.CheckoutToken = input.CheckoutToken;
        order.CheckoutRequestHash = requestHash;
        order.Items = cart.Select(item => new OrderItem
            {
                ProductId = variants[item.ProductVariantId].ProductId,
                Quantity = item.Quantity,
                UnitPrice = item.Price,
                VariantSize = variants[item.ProductVariantId].Size,
                StockAccountId = stock.ContainsKey(item.ProductId) ? item.ProductId : null,
                StockUnitsPerItem = stock.ContainsKey(item.ProductId) ? variants[item.ProductVariantId].StockUnitsPerItem : null,
                StockUnit = stock.TryGetValue(item.ProductId, out var account) ? account.Unit : null
            }).ToList();
        try { await _orders.PlaceAsync(order, HttpContext.RequestAborted); }
        catch (CheckoutConflictException) { return Conflict("تم استعمال هذا التأكيد لطلب مختلف. افتح صفحة إتمام الطلب من جديد."); }
        catch (ShippingQuoteExpiredException)
        {
            input.QuoteToken = null;
            ModelState.Remove("Input.QuoteToken");
            ModelState.AddModelError("", "انتهت صلاحية السعر. احسب التوصيل من جديد.");
            return View("Index", await BuildViewModel(cart, input));
        }
        catch (DbUpdateException)
        {
            ModelState.AddModelError("", "تعذر حفظ الطلب. لم يتم تأكيده؛ راجع البيانات وحاول مرة أخرى.");
            return View("Index", await BuildViewModel(cart, input));
        }
        MarkCheckoutComplete(input.CheckoutToken.Value);
        return RedirectToAction(nameof(Confirmation));
    }

    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Confirmation()
    {
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        // Only the latest completed checkout in this server session grants receipt access.
        // Never accept an order ID, checkout token or phone number from a URL/form here.
        if (!Guid.TryParse(HttpContext.Session.GetString("CompletedCheckoutToken"), out var token) || token == Guid.Empty)
            return RedirectToAction("Index", "Home");
        var receipt = await _context.Orders.AsNoTracking().Where(order => order.CheckoutToken == token)
            .Select(order => new CheckoutReceipt(order.OrderId, order.OrderDate, order.Items.Sum(item => item.Quantity),
                order.Items.Sum(item => item.Quantity * item.UnitPrice), order.ShippingCost, order.TotalAmount,
                order.Status, order.PaymentMethod) { OriginalShippingCost = order.OriginalShippingCost }).SingleOrDefaultAsync(HttpContext.RequestAborted);
        if (receipt == null) return RedirectToAction("Index", "Home");
        // Current product name (it may have been renamed since); archived or deleted products fall back to the id.
        var rows = await (from item in _context.OrderItems.AsNoTracking()
                where item.OrderId == receipt.OrderId
                join product in _context.Products.AsNoTracking() on item.ProductId equals product.ProductId into products
                from product in products.DefaultIfEmpty()
                orderby item.OrderItemId
                select new { item.ProductId, Name = product == null ? null : product.Name, item.VariantSize, item.Quantity, item.UnitPrice })
            .ToListAsync(HttpContext.RequestAborted);
        var lines = rows.Select(row => new CheckoutReceiptLine(
            string.IsNullOrWhiteSpace(row.Name) ? "منتج #" + row.ProductId : row.Name, row.VariantSize, row.Quantity, row.UnitPrice)).ToList();
        return View(receipt with { Lines = lines });
    }

    private void MarkCheckoutComplete(Guid token)
    {
        var key = token.ToString("D");
        // A late retry must not clear a new basket created after the original checkout.
        if (HttpContext.Session.GetString("CompletedCheckoutToken") == key) return;
        HttpContext.Session.Remove("Cart");
        HttpContext.Session.SetString("CompletedCheckoutToken", key);
    }

    private Task<List<PaymentAccount>> PaymentAccounts() => _context.PaymentAccounts.AsNoTracking().ToListAsync(HttpContext.RequestAborted);

    private async Task<CheckoutViewModel> BuildViewModel(List<CartItem> cart, CheckoutInput input) => new()
    {
        CartItems = cart,
        Input = input,
        CartTotal = cart.Sum(item => item.SubTotal),
        Promotion = await _promotions.GetActiveAsync(DateTime.UtcNow, HttpContext.RequestAborted),
        Transfers = PaymentMethods.Transfers(await PaymentAccounts()),
        QuotedFee = ReadCurrentQuote(input, cart)?.ShippingFee,
        HomeDestinations = _quotes?.CheckoutEnabled == true ? _quotes.HomeDestinations : null,
        ShippingRates = _quotes?.CheckoutEnabled == true ? [] : await _context.ShippingRates.AsNoTracking()
            .Where(rate => rate.Price >= 0 && rate.CityName != "")
            .OrderBy(rate => rate.Region).ThenBy(rate => rate.Price).ThenBy(rate => rate.CityName).ToListAsync()
    };

    private OrderShippingQuote? ReadCurrentQuote(CheckoutInput input, List<CartItem> cart)
    {
        if (_quotes?.CheckoutEnabled != true || input.CheckoutToken is not { } token ||
            input.CarrierDestination is not { Length: > 0 and <= 128 } key ||
            !_quotes.HomeDestinations.TryGetValue(key, out var destination))
            return null;

        return _quotes.ReadSnapshot(input.QuoteToken, token, destination, QuoteLines(cart));
    }

    private static QuoteCartLine[] QuoteLines(List<CartItem> cart) =>
        cart.Select(item => new QuoteCartLine(item.ProductVariantId, item.Quantity, item.Price)).ToArray();

    private Task<Dictionary<int, ProductVariant>> LoadVariants(List<CartItem> cart)
    {
        var ids = cart.Select(item => item.ProductVariantId).ToArray();
        return _context.ProductVariants.AsNoTracking().Include(variant => variant.Product)
            .Where(variant => ids.Contains(variant.ProductVariantId))
            .ToDictionaryAsync(variant => variant.ProductVariantId);
    }

    private static bool RefreshPrices(List<CartItem> cart, Dictionary<int, ProductVariant> variants, out bool changed)
    {
        changed = false;
        if (cart.Any(item => !variants.TryGetValue(item.ProductVariantId, out var variant) ||
            variant.Product == null || variant.Price <= 0 || variant.IsArchived || variant.Product.IsArchived)) return false;
        foreach (var item in cart)
        {
            var variant = variants[item.ProductVariantId];
            changed |= item.Price != variant.Price;
            item.Price = variant.Price;
            item.ProductId = variant.ProductId;
            item.ProductName = $"{variant.Product.Name} ({variant.Size})";
            item.ImageUrl = variant.Product.ImageUrl;
        }
        return true;
    }

    private static bool IsValidCart(List<CartItem> cart) => cart.Count is > 0 and <= 100 &&
        cart.All(item => item != null && item.ProductVariantId > 0 && CartLimits.CanAdd(0, item.Quantity)) &&
        cart.Select(item => item.ProductVariantId).Distinct().Count() == cart.Count;

    private IActionResult InvalidCart()
    {
        TempData["CartError"] = "بعض المنتجات في سلتك لم تعد متاحة. راجعي السلة.";
        return RedirectToAction("Index", "Cart");
    }

    private List<CartItem> GetCart()
    {
        var json = HttpContext.Session.GetString("Cart");
        if (string.IsNullOrEmpty(json)) return new();
        try { return JsonSerializer.Deserialize<List<CartItem>>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }
}
