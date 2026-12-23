using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Infrastructure.Services.Channels;

namespace IVA.HotelManagement.Web.Models;

// Platform form for a hotel's Channex connection info (stored encrypted in the DB). The hotel turns Channex
// on by choosing it as its channel source; saving re-verifies a connection that is already in use.
public sealed class ChannexConnectViewModel
{
    // Left blank on edit keeps the currently saved key (we never send the real key to the browser).
    [Display(Name = "API Anahtarı")]
    public string? ApiKey { get; set; }

    [Required(ErrorMessage = "Property ID zorunludur.")]
    [Display(Name = "Property ID")]
    public string PropertyId { get; set; } = string.Empty;

    [Required]
    [Display(Name = "Saat dilimi")]
    public string TimeZoneId { get; set; } = "Europe/Istanbul";

    [Range(1, 500, ErrorMessage = "Ufuk (gün) 1–500 arasında olmalıdır.")]
    [Display(Name = "Senkronizasyon ufku (gün)")]
    public int HorizonDays { get; set; } = 90;

    // Only the two fixed Channex hosts; no URL is ever accepted from the form.
    [Display(Name = "Ortam")]
    public ChannexEnvironment Environment { get; set; } = ChannexEnvironment.Staging;

    // Required when Environment differs from the saved one: switching is an explicit re-setup.
    public bool ConfirmEnvironmentChange { get; set; }

    // View state (not posted): whether a key is already saved, and where creds currently come from.
    public bool HasSavedApiKey { get; set; }
    public bool SavedInDatabase { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
}
