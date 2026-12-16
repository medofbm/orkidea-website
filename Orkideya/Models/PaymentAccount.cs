using System.ComponentModel.DataAnnotations;

namespace Orkideya.Models;

/// <summary>
/// Transfer account the owner edits on the admin page «طرق الدفع». One row per method (lypay, onepay, bank),
/// created on first save. A method shows at checkout only when enabled and its account number is set.
/// </summary>
public sealed class PaymentAccount
{
    [Key, MaxLength(16)] public required string Method { get; set; }
    public bool IsEnabled { get; set; }
    [MaxLength(100)] public string Holder { get; set; } = "";
    [MaxLength(100)] public string Account { get; set; } = "";
    [MaxLength(300)] public string? Note { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    [MaxLength(450)] public string? UpdatedBy { get; set; }
}
