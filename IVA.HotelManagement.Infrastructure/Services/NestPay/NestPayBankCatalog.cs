using Microsoft.Extensions.Configuration;
using IVA.HotelManagement.Core.Models;

namespace IVA.HotelManagement.Infrastructure.Services.NestPay;

public sealed class NestPayBank
{
    public string Name { get; set; } = "";
    public bool Verified { get; set; }
    public string TestGateway { get; set; } = "";
    public string TestApi { get; set; } = "";
    public string LiveGateway { get; set; } = "";
    public string LiveApi { get; set; } = "";
}

/// <summary>Only deployment configuration may choose bank addresses. Tenant input contains a catalog id, never a URL.</summary>
public sealed class NestPayBankCatalog(IConfiguration configuration)
{
    private readonly IReadOnlyDictionary<string, NestPayBank> banks =
        configuration.GetSection("NestPay:Banks").Get<Dictionary<string, NestPayBank>>() ?? [];

    public IReadOnlyDictionary<string, NestPayBank> Banks => banks;
    public NestPayBank? Find(string? bank) => bank == null ? null : banks.GetValueOrDefault(bank);

    public bool IsVerified(NestPaySettings settings) => Find(settings.Bank)?.Verified == true
        && Gateway(new NestPaySettings { Bank = settings.Bank, Environment = "live" }) != null
        && Api(new NestPaySettings { Bank = settings.Bank, Environment = "live" }) != null;
    public Uri? Gateway(NestPaySettings settings) => Endpoint(settings, false);
    public Uri? Api(NestPaySettings settings) => Endpoint(settings, true);

    private Uri? Endpoint(NestPaySettings settings, bool api)
    {
        var bank = Find(settings.Bank);
        var address = settings.Environment switch
        {
            "sandbox" => api ? bank?.TestApi : bank?.TestGateway,
            "live" => api ? bank?.LiveApi : bank?.LiveGateway,
            _ => null
        };
        return address?.Contains("TEYIT", StringComparison.OrdinalIgnoreCase) != true && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment) ? uri : null;
    }
}
