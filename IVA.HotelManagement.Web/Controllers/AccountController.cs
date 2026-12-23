using IVA.HotelManagement.Core.Entities;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.Extensions.Options;
using IVA.HotelManagement.Web.Platform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Filters;
using IVA.HotelManagement.Web.Infrastructure;

namespace IVA.HotelManagement.Web.Controllers;

public class AccountController : Controller
{
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly TenantAuthentication _tenantAuthentication;
    private readonly TenantRequest _tenantRequest;
    private readonly bool _tenantHosting;
    private readonly PlatformAuthorization _platformAuthorization;
    private readonly PlatformMfa _platformMfa;

    public AccountController(SignInManager<ApplicationUser> signInManager, UserManager<ApplicationUser> userManager,
        TenantAuthentication tenantAuthentication, TenantRequest tenantRequest, IOptions<TenantHostingOptions> tenantOptions,
        PlatformAuthorization platformAuthorization, PlatformMfa platformMfa)
    {
        _signInManager = signInManager;
        _userManager = userManager;
        _tenantAuthentication = tenantAuthentication;
        _tenantRequest = tenantRequest;
        _tenantHosting = tenantOptions.Value.EnableMultiTenantHosting;
        _platformAuthorization = platformAuthorization;
        _platformMfa = platformMfa;
    }

    // Platform host (super-admin console): standard Identity, no tenant-role gate.
    private bool _platformLogin => _tenantHosting && _tenantRequest.IsPlatform;

    private IActionResult AlreadySignedIn(string? returnUrl) => _platformLogin
        ? SafePlatformRedirect(returnUrl)
        : Redirect("/Admin/Dashboard");

    // Each host serves only its own sign-in addresses: the hotel's under /Admin, the platform's under /Platform;
    // the other panel's address is not found. In multi-tenant hosting TenantEndpointBoundaryMiddleware already
    // answers 404 before authorization runs; this covers single-tenant mode.
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!PanelAuthPaths.ServedOnHost(Request.Path.Value, _platformLogin)) context.Result = NotFound();
    }

    // Old /Account/... addresses (and the old conventional /Admin/Account/...) keep working: they move permanently,
    // keeping the method, form and query (e.g. returnUrl). Browsers keep a #fragment such as an old reset link's code.
    [AcceptVerbs("GET", "HEAD", "POST")]
    [Route("/Account")]
    [Route("/Account/{legacy}")]
    [Route("/Admin/Account")]
    [Route("/Admin/Account/{legacy}")]
    [IgnoreAntiforgeryToken] // Nothing is processed here; the new address validates the form.
    public IActionResult LegacyRedirect(string? legacy)
    {
        var target = PanelAuthPaths.LegacyTarget(legacy, _platformLogin);
        return target == null ? NotFound() : RedirectPermanentPreserveMethod(target + Request.QueryString);
    }

    [HttpGet(PanelAuthPaths.Login)]
    [HttpGet(PanelAuthPaths.PlatformLogin)]
    public async Task<IActionResult> Login(string? returnUrl = null)
    {
        if (_platformLogin && User.Identity?.IsAuthenticated == true && !_platformAuthorization.IsOwner(User))
            await PlatformLoginFlow.RejectSessionAsync(HttpContext);
        if (User.Identity?.IsAuthenticated == true)
            return AlreadySignedIn(returnUrl);

        ViewData["ReturnUrl"] = returnUrl;
        ViewData["PlatformLogin"] = _platformLogin;
        return View();
    }

    [HttpPost(PanelAuthPaths.Login)]
    [HttpPost(PanelAuthPaths.PlatformLogin)]
    [IgnoreAntiforgeryToken] // Doğrulama aşağıda: reddi gövdesiz 400 yerine kullanıcıya anlamlı bir yanıt olur.
    [EnableRateLimiting("loginByIp")]
    public async Task<IActionResult> Login(LoginViewModel model, string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl;
        ViewData["PlatformLogin"] = _platformLogin;

        if (_platformLogin && User.Identity?.IsAuthenticated == true && !_platformAuthorization.IsOwner(User))
        {
            await PlatformLoginFlow.RejectSessionAsync(HttpContext);
            ModelState.Clear();
            ModelState.AddModelError(string.Empty, "Giriş formunun süresi doldu. Lütfen yeniden deneyin.");
            return View(new LoginViewModel { Email = model.Email, RememberMe = model.RememberMe });
        }

        // Red iki şekilde gelir: form iki kez gönderildi (ilki oturumu açtı, belirteç artık anonim kullanıcıya ait)
        // ya da form bayatladı. Hiçbir durumda şifre denenmez; açık oturum panele, kalanlar yeni belirteçli forma döner.
        if (!await HttpContext.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(HttpContext))
        {
            if (User.Identity?.IsAuthenticated == true)
                return AlreadySignedIn(returnUrl);
            ModelState.Clear();
            ModelState.AddModelError(string.Empty, "Giriş formunun süresi doldu. Lütfen yeniden deneyin.");
            return View(new LoginViewModel { Email = model.Email, RememberMe = model.RememberMe });
        }

        if (!ModelState.IsValid)
            return View(model);

        var ownerCandidate = await _userManager.FindByEmailAsync(model.Email);
        if (ownerCandidate != null && _platformAuthorization.IsConfiguredOwner(ownerCandidate))
        {
            var allowedHere = !_tenantHosting || _platformLogin
                || (await _tenantAuthentication.GetRoleAsync(ownerCandidate.Id) is { } ownerRole && Enum.IsDefined(ownerRole));
            var safeReturn = _platformLogin
                ? IVA.HotelManagement.Web.Infrastructure.PlatformLoginFlow.SafeReturnUrl(returnUrl, Url.IsLocalUrl)
                : (Url.IsLocalUrl(returnUrl) ? returnUrl! : "/Admin/Dashboard");
            if (allowedHere && await _platformMfa.BeginAsync(HttpContext, ownerCandidate, model.Password, model.RememberMe, safeReturn))
                return Redirect(PanelAuthPaths.TwoFactorFor(_platformLogin));
            ModelState.AddModelError(string.Empty, "E-posta veya şifre hatalı.");
            return View(model);
        }

        var result = Microsoft.AspNetCore.Identity.SignInResult.Failed;
        if (_tenantHosting && !_platformLogin)
        {
            var candidate = await _userManager.FindByEmailAsync(model.Email);
            if (candidate != null && await _tenantAuthentication.GetRoleAsync(candidate.Id) is { } role && Enum.IsDefined(role))
            {
                try { result = await _signInManager.PasswordSignInAsync(candidate, model.Password, model.RememberMe, lockoutOnFailure: true); }
                catch (UnauthorizedAccessException) { result = Microsoft.AspNetCore.Identity.SignInResult.Failed; }
            }
        }
        else if (ownerCandidate != null)
        {
            if (_platformLogin)
                // Parola/kilit sayacı korunur; sahip olmayan hesaba platform çerezi verilmez.
                await _signInManager.CheckPasswordSignInAsync(ownerCandidate, model.Password, lockoutOnFailure: true);
            else result = await _signInManager.PasswordSignInAsync(ownerCandidate, model.Password, model.RememberMe, lockoutOnFailure: true);
        }

        if (result.Succeeded)
        {
            if (_platformLogin)
                return SafePlatformRedirect(returnUrl);

            var user = await _userManager.FindByEmailAsync(model.Email);
            if (user != null)
            {
                if (_tenantHosting)
                {
                    var role = await _tenantAuthentication.GetRoleAsync(user.Id);
                    return RedirectToLocal(returnUrl ?? (role is TenantRole.Owner or TenantRole.Administrator or TenantRole.Staff ? "/Admin/Dashboard" : "/"));
                }
                if (await _userManager.IsInRoleAsync(user, "Admin") ||
                    await _userManager.IsInRoleAsync(user, "Manager"))
                {
                    return RedirectToLocal(returnUrl ?? "/Admin/Dashboard");
                }
            }
            return RedirectToLocal(returnUrl ?? "/");
        }

        if (result.IsLockedOut)
        {
            ModelState.AddModelError(string.Empty, "Hesabınız geçici olarak kilitlendi. Lütfen 5 dakika sonra tekrar deneyin.");
            return View(model);
        }

        ModelState.AddModelError(string.Empty, "E-posta veya şifre hatalı.");
        return View(model);
    }

    [HttpPost(PanelAuthPaths.Logout)]
    [HttpPost(PanelAuthPaths.PlatformLogout)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        // Determine the platform context from the trusted request/host, before signing out.
        var platform = _platformLogin;
        await _platformMfa.CancelAsync(HttpContext);
        await _signInManager.SignOutAsync();
        await HttpContext.SignOutAsync(PlatformMfa.Scheme);
        // A platform admin stays on the platform host's own login screen — never the hotel public site.
        if (platform) return Redirect(PanelAuthPaths.PlatformLogin);
        return RedirectToAction("Index", "Home");
    }

    [HttpGet(PanelAuthPaths.ChangePassword)]
    [HttpGet(PanelAuthPaths.PlatformChangePassword)]
    [Microsoft.AspNetCore.Authorization.Authorize]
    public IActionResult ChangePassword()
    {
        return View();
    }

    [HttpPost(PanelAuthPaths.ChangePassword)]
    [HttpPost(PanelAuthPaths.PlatformChangePassword)]
    [ValidateAntiForgeryToken]
    [Microsoft.AspNetCore.Authorization.Authorize]
    public async Task<IActionResult> ChangePassword(string currentPassword, string newPassword, string confirmPassword)
    {
        if (newPassword != confirmPassword)
        {
            TempData["Error"] = "Yeni şifreler eşleşmiyor.";
            return View();
        }

        var user = await _userManager.GetUserAsync(User);
        if (user == null) return Redirect(PanelAuthPaths.LoginFor(_platformLogin));

        var result = await _userManager.ChangePasswordAsync(user, currentPassword, newPassword);
        if (result.Succeeded)
        {
            await _signInManager.RefreshSignInAsync(user);
            TempData["Success"] = "Şifre başarıyla güncellendi.";
            return _platformLogin ? Redirect("/Platform") : Redirect("/Admin/Dashboard");
        }

        TempData["Error"] = string.Join(", ", result.Errors.Select(e => e.Description));
        return View();
    }

    [Route(PanelAuthPaths.AccessDenied)]
    [Route(PanelAuthPaths.PlatformAccessDenied)]
    public IActionResult AccessDenied()
    {
        return View();
    }

    [HttpGet(PanelAuthPaths.TwoFactor)]
    [HttpGet(PanelAuthPaths.PlatformTwoFactor)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> PlatformTwoFactor()
    {
        var pending = await _platformMfa.ReadAsync(HttpContext);
        if (pending == null) return Redirect(PanelAuthPaths.LoginFor(_platformLogin));
        return await MfaViewAsync(pending);
    }

    [HttpPost(PanelAuthPaths.TwoFactor)]
    [HttpPost(PanelAuthPaths.PlatformTwoFactor)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("loginByIp")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> PlatformTwoFactor([FromForm] string? code, [FromForm] bool recovery = false)
    {
        if (code?.Length > 128) code = null;
        PlatformMfa.Completion? result;
        try { result = await _platformMfa.CompleteAsync(HttpContext, code, recovery); }
        catch (UnauthorizedAccessException) { return Redirect(PanelAuthPaths.LoginFor(_platformLogin)); }
        if (result?.Succeeded == true)
            return result.RecoveryCodes == null ? Redirect(result.ReturnUrl)
                : View("PlatformRecoveryCodes", new PlatformRecoveryCodesViewModel(result.RecoveryCodes, result.ReturnUrl));
        if (result?.Enroll == true) return Redirect(PanelAuthPaths.TwoFactorFor(_platformLogin));
        var pending = await _platformMfa.ReadAsync(HttpContext);
        if (pending == null) return Redirect(PanelAuthPaths.LoginFor(_platformLogin));
        ModelState.AddModelError(string.Empty, "Kod doğrulanamadı veya daha önce kullanıldı.");
        return await MfaViewAsync(pending);
    }

    [HttpGet(PanelAuthPaths.PlatformRecoveryCodes)]
    [Microsoft.AspNetCore.Authorization.Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> PlatformRecoveryCodes()
    {
        if (!_platformLogin || !_platformAuthorization.IsOwner(User)) return NotFound();
        var user = await _userManager.GetUserAsync(User);
        return user == null ? NotFound() : View("PlatformRecoveryManagement", new PlatformRecoveryManagementViewModel(await _userManager.CountRecoveryCodesAsync(user)));
    }

    [HttpPost(PanelAuthPaths.PlatformRecoveryCodes)]
    [Microsoft.AspNetCore.Authorization.Authorize]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("loginByIp")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> PlatformRecoveryCodes([FromForm] string? password, [FromForm] string? code)
    {
        if (!_platformLogin || !_platformAuthorization.IsOwner(User)) return NotFound();
        string[]? codes = null;
        try { if (code?.Length <= 16) codes = await _platformMfa.RegenerateRecoveryCodesAsync(HttpContext, password, code); }
        catch (Exception) { /* Do not expose credentials, codes, provider errors or protected token contents. */ }
        if (codes != null) return View("PlatformRecoveryCodes", new PlatformRecoveryCodesViewModel(codes, "/Platform"));
        ModelState.Clear();
        ModelState.AddModelError(string.Empty, "Şifre veya doğrulama kodu geçersiz. Kullanılmamış bir doğrulama koduyla tekrar deneyin.");
        var user = await _userManager.GetUserAsync(User);
        return View("PlatformRecoveryManagement", new PlatformRecoveryManagementViewModel(user == null ? 0 : await _userManager.CountRecoveryCodesAsync(user)));
    }

    private async Task<IActionResult> MfaViewAsync(PlatformMfa.Pending pending)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Frame-Options"] = "DENY";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        var enroll = !pending.User.TwoFactorEnabled;
        var key = enroll ? await _userManager.GetAuthenticatorKeyAsync(pending.User) : null;
        return View("PlatformTwoFactor", new PlatformMfaViewModel(enroll, key,
            key == null ? null : PlatformAuthenticatorQr.CreateDataUri(pending.User.Email ?? pending.User.UserName ?? "Platform", key)));
    }

    private IActionResult RedirectToLocal(string returnUrl)
    {
        if (Url.IsLocalUrl(returnUrl))
            return Redirect(returnUrl);
        return RedirectToAction("Index", "Home");
    }

    // Platform users must land on /Platform, never the hotel public site — even when returnUrl is
    // missing, external, or otherwise unsafe. The host/request context decides platform, not returnUrl.
    private IActionResult SafePlatformRedirect(string? returnUrl) =>
        Redirect(IVA.HotelManagement.Web.Infrastructure.PlatformLoginFlow.SafeReturnUrl(returnUrl, Url.IsLocalUrl));
}

public sealed record PlatformMfaViewModel(bool Enroll, string? SetupKey, string? QrCodeDataUri = null);
public sealed record PlatformRecoveryCodesViewModel(string[] Codes, string ReturnUrl);
public sealed record PlatformRecoveryManagementViewModel(int Remaining);

// ViewModel — aynı dosyada veya ayrı dosyada olabilir
public class LoginViewModel
{
    [System.ComponentModel.DataAnnotations.Required(ErrorMessage = "E-posta zorunludur.")]
    [System.ComponentModel.DataAnnotations.EmailAddress(ErrorMessage = "Geçerli bir e-posta girin.")]
    public string Email { get; set; } = string.Empty;

    [System.ComponentModel.DataAnnotations.Required(ErrorMessage = "Şifre zorunludur.")]
    [System.ComponentModel.DataAnnotations.DataType(System.ComponentModel.DataAnnotations.DataType.Password)]
    public string Password { get; set; } = string.Empty;

    [System.ComponentModel.DataAnnotations.Display(Name = "Beni Hatırla")]
    public bool RememberMe { get; set; }
}
