extern alias WebHost;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.Logging;
using Xunit;
using Provider = WebHost::IVA.HotelManagement.Web.Infrastructure.DecimalFormBindingProvider;

namespace IVA.HotelManagement.Tests;

public sealed class DecimalBodyContractTests
{
    [Fact]
    public async Task ActualMvcRetainsJsonBodyFormatterWhileDotAndCommaFormAmountsMatch()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear(); builder.Configuration.AddInMemoryCollection(); builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers(options => options.ModelBinderProviders.Insert(0, new Provider()))
            .ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new AssemblyPart(typeof(DecimalBodyProbeController).Assembly));
            });
        await using var app = builder.Build(); app.MapControllers(); await app.StartAsync();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        using (var json = await client.PostAsJsonAsync("/decimal-body-probe", 20.25m))
        { Assert.Equal(HttpStatusCode.OK, json.StatusCode); Assert.Equal(20.25m, await json.Content.ReadFromJsonAsync<decimal>()); }
        foreach (var amount in new[] { "20.25", "20,25" })
        {
            using var form = await client.PostAsync("/decimal-form-probe", new FormUrlEncodedContent(new Dictionary<string,string> { ["amount"] = amount }));
            Assert.Equal(HttpStatusCode.OK, form.StatusCode); Assert.Equal(20.25m, await form.Content.ReadFromJsonAsync<decimal>());
        }
        await app.StopAsync();
    }
}

[ApiController]
public sealed class DecimalBodyProbeController : ControllerBase
{
    [HttpPost("/decimal-body-probe")] public IActionResult Body([FromBody] decimal amount) => Ok(amount);
    [HttpPost("/decimal-form-probe")] public IActionResult Form([FromForm] decimal amount) => Ok(amount);
}
