using System.ComponentModel.DataAnnotations;
using System.Text.Encodings.Web;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Security;
using IVA.HotelManagement.Web.Services;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Controllers;

// Hotel panel password recovery, under /Admin. Old /Account/... addresses redirect (AccountController.LegacyRedirect).
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TenantAccountRecoveryController(TenantPasswordRecovery recovery, IEmailService email,
    TenantRequest tenant, IOptions<TenantHostingOptions> hosting) : Controller
{
    public const string Confirmation = "Bu otele bağlı bir hesabınız varsa şifre yenileme bağlantısı e-posta adresinize gönderilecektir.";
    public const string InvalidLink = "Bağlantı geçersiz, süresi dolmuş veya daha önce kullanılmış. Yeni bir bağlantı isteyin.";
    private bool Available => hosting.Value.EnableMultiTenantHosting && tenant.Tenant != null && !tenant.IsPlatform;

    [HttpGet(PanelAuthPaths.ForgotPassword)]
    public IActionResult ForgotPassword() => Available ? Page("ForgotPassword", new ForgotPasswordForm()) : NotFound();

    [HttpPost(PanelAuthPaths.ForgotPassword), ValidateAntiForgeryToken, EnableRateLimiting("passwordRecoveryByIp")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordForm form, CancellationToken ct)
    {
        if (!Available) return NotFound();
        if (!ModelState.IsValid) return Page("ForgotPassword", form);
        try
        {
            var issued = await recovery.IssueAsync(form.Email, Request.Host.ToString(), ct);
            if (issued is { } ticket)
            {
                // Fragment never reaches HTTP/query/access logs; the reset page removes it from history.
                var link = $"{Request.Scheme}://{Request.Host}{Request.PathBase}{PanelAuthPaths.ResetPassword}#code={Uri.EscapeDataString(ticket.Code)}";
                await email.SendEmailAsync(ticket.User.Email!, ticket.User.FullName, "Şifre yenileme",
                    $"<p>Şifrenizi yenilemek için aşağıdaki bağlantıyı kullanın. Bağlantı 30 dakika geçerlidir ve bir kez kullanılabilir.</p><p><a href=\"{HtmlEncoder.Default.Encode(link)}\">Şifremi yenile</a></p><p>Bu isteği siz yapmadıysanız işlem yapmanız gerekmez.</p>");
            }
        }
        catch (Exception) { /* Same public response; never log an address, token, body or provider error. */ }
        ViewData["Confirmation"] = Confirmation;
        ModelState.Clear();
        return Page("ForgotPassword", new ForgotPasswordForm());
    }

    [HttpGet(PanelAuthPaths.ResetPassword)]
    public IActionResult ResetPassword() => Available ? Page("ResetPassword", new ResetPasswordForm()) : NotFound();

    [HttpPost(PanelAuthPaths.ResetPassword), ValidateAntiForgeryToken, EnableRateLimiting("passwordResetByIp")]
    public async Task<IActionResult> ResetPassword(ResetPasswordForm form, CancellationToken ct)
    {
        if (!Available) return NotFound();
        if (ModelState.IsValid)
        {
            try
            {
                var result = await recovery.ResetAsync(form.Code, Request.Host.ToString(), form.Password, ct);
                if (result.Succeeded)
                {
                    ViewData["ResetComplete"] = true;
                    ModelState.Clear();
                    return Page("ResetPassword", new ResetPasswordForm());
                }
                foreach (var error in result.Errors)
                    ModelState.AddModelError(string.Empty, error.Code switch
                    {
                        "PasswordTooShort" => PasswordPolicy.LengthError,
                        "PasswordRequiresUpper" => "Şifre en az bir büyük harf içermelidir.",
                        "PasswordRequiresLower" => "Şifre en az bir küçük harf içermelidir.",
                        "PasswordRequiresDigit" => "Şifre en az bir rakam içermelidir.",
                        "PasswordRequiresNonAlphanumeric" => "Şifre en az bir özel karakter içermelidir.",
                        _ => InvalidLink
                    });
            }
            catch (Exception) { ModelState.AddModelError(string.Empty, InvalidLink); }
        }
        // The retry keeps only the protected code. Neither password may be rendered from ModelState.
        foreach (var name in new[] { nameof(form.Password), nameof(form.ConfirmPassword) })
        {
            var errors = ModelState[name]?.Errors.Select(e => e.ErrorMessage).ToArray() ?? [];
            ModelState.Remove(name);
            foreach (var error in errors) ModelState.AddModelError(name, error);
        }
        form.Password = form.ConfirmPassword = string.Empty;
        return Page("ResetPassword", form);
    }

    private ViewResult Page(string name, object form)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return View($"~/Views/Account/{name}.cshtml", form);
    }
}

public sealed class ForgotPasswordForm
{
    [Required(ErrorMessage = "E-posta zorunludur.")]
    [EmailAddress(ErrorMessage = "Geçerli bir e-posta girin.")]
    [StringLength(254, ErrorMessage = "E-posta en fazla 254 karakter olabilir.")]
    public string Email { get; set; } = string.Empty;
}

public sealed class ResetPasswordForm
{
    [Required(ErrorMessage = TenantAccountRecoveryController.InvalidLink)]
    [StringLength(16384, ErrorMessage = TenantAccountRecoveryController.InvalidLink)]
    public string Code { get; set; } = string.Empty;
    [Required(ErrorMessage = "Yeni şifre zorunludur.")]
    [MinLength(PasswordPolicy.MinimumLength, ErrorMessage = PasswordPolicy.LengthError)]
    [MaxLength(128, ErrorMessage = "Şifre en fazla 128 karakter olabilir.")]
    [DataType(DataType.Password)]
    public string Password { get; set; } = string.Empty;
    [Required(ErrorMessage = "Şifre tekrarı zorunludur.")]
    [Compare(nameof(Password), ErrorMessage = "Yeni şifreler eşleşmiyor.")]
    [DataType(DataType.Password)]
    public string ConfirmPassword { get; set; } = string.Empty;
}
