using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>Kurulum sihirbazını HTTP üzerinden adım adım süren test yardımcısı (docs/SETUP_WIZARD_REDESIGN.md).</summary>
public static class SetupWizardDriver
{
    /// <summary>Geçerli (mod 97) sentetik Türkiye IBAN'ı; formatlı hali <see cref="ValidIbanFormatted"/>.</summary>
    public const string ValidIban = "TR400006200000000000000001";
    public const string ValidIbanFormatted = "TR40 0006 2000 0000 0000 0000 01";

    public sealed record Options
    {
        public string BusinessName { get; init; } = "Synthetic Hotel";
        public string BusinessType { get; init; } = "hotel";
        public string ContactEmail { get; init; } = "owner@example.test";
        public string RoomTypeName { get; init; } = "Standart Oda";
        public int RoomCount { get; init; } = 1;
        public string? CodePrefix { get; init; }
        public int FirstNumber { get; init; } = 101;
        public decimal BasePrice { get; init; } = 1000;
        public string? Iban { get; init; } = ValidIban;
        public bool PayAtHotel { get; init; }
        /// <summary>Açılacak ek diller ve oda tipinin o dildeki adı (Türkçe her zaman açık).</summary>
        public IReadOnlyDictionary<string, string> Languages { get; init; } = new Dictionary<string, string>();
        public string? CompanyTitle { get; init; } = "Synthetic Turizm Ltd. Şti.";
        /// <summary>"publish" ya da "panel".</summary>
        public string FinishMode { get; init; } = "publish";
        /// <summary>7. adım (tema ve görseller); verilmezse adım atlanır.</summary>
        public Func<HttpClient, Task>? Images { get; init; }
    }

    public static async Task<HttpResponseMessage> CompleteAsync(HttpClient client, Options options)
    {
        await StepAsync(client, 1, new()
        {
            ["BusinessName"] = options.BusinessName, ["BusinessType"] = options.BusinessType,
            ["ContactEmail"] = options.ContactEmail, ["ContactPhone"] = "+90 555 000 00 00",
            ["ContactAddress"] = "Synthetic Cad. 1, Muğla"
        });

        await StepAsync(client, 2, new()
        {
            ["Types[0].Id"] = "0", ["Types[0].Name"] = options.RoomTypeName, ["Types[0].Count"] = options.RoomCount.ToString(),
            ["Types[0].CodePrefix"] = options.CodePrefix ?? "", ["Types[0].FirstNumber"] = options.FirstNumber.ToString(),
            ["Types[0].BaseGuestCount"] = "2", ["Types[0].Capacity"] = "2", ["Types[0].MaxChildren"] = "0"
        });

        var prices = await IsolatedSaasHost.PageAsync(client, "/Setup/Step/3");
        var typeId = IsolatedSaasHost.Input(prices, "Types[0].RoomTypeId");
        await StepAsync(client, 3, new()
        {
            ["Types[0].RoomTypeId"] = typeId, ["Types[0].BasePrice"] = options.BasePrice.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Types[0].ExtraGuestPrice"] = "0", ["Types[0].BreakfastPrice"] = "0"
        });

        await StepAsync(client, 4, new()
        {
            ["CheckInTime"] = "15:00", ["CheckOutTime"] = "11:00", ["PetsPolicy"] = "not_allowed", ["SmokingPolicy"] = "not_allowed",
            ["VatRate"] = "10", ["AccommodationRate"] = "2", ["RatesConfirmed"] = "true",
            ["FreeCancellationDays"] = "14", ["PrepaymentNights"] = "1", ["NoShowMaxNights"] = "1"
        });

        var payment = new Dictionary<string, string>
        {
            ["CreditCardMinutes"] = "30", ["BankTransferHours"] = "2", ["WesternUnionHours"] = "6",
            ["PayAtHotelEnabled"] = options.PayAtHotel ? "true" : "false"
        };
        if (options.Iban != null)
        {
            payment["BankName"] = "Synthetic Bank";
            payment["BankAccountHolder"] = "Synthetic Holder";
            payment["BankIban"] = options.Iban;
        }
        await StepAsync(client, 5, payment);

        var content = await IsolatedSaasHost.PageAsync(client, "/Setup/Step/6");
        var languageForm = new Dictionary<string, string>();
        for (var i = 0; TryInput(content, $"Languages[{i}].Code") is { } code; i++)
        {
            languageForm[$"Languages[{i}].Code"] = code;
            languageForm[$"Languages[{i}].TypeNames[0].RoomTypeId"] = typeId;
            if (options.Languages.TryGetValue(code, out var name))
            {
                languageForm[$"Languages[{i}].Enabled"] = "true";
                languageForm[$"Languages[{i}].TypeNames[0].Name"] = name;
            }
        }
        await StepAsync(client, 6, languageForm);

        if (options.Images != null) await options.Images(client);
        else await StepAsync(client, 7, new() { ["nav"] = "skip" });

        if (options.CompanyTitle != null) await StepAsync(client, 8, new() { ["CompanyTitle"] = options.CompanyTitle });
        else await StepAsync(client, 8, new() { ["nav"] = "skip" });

        return await IsolatedSaasHost.PostAsync(client, "/Setup/Step/9", "/Setup/Finish", new() { ["mode"] = options.FinishMode });
    }

    /// <summary>Bir adımı kaydeder; sonraki adıma yönlenmeyi doğrular.</summary>
    public static async Task StepAsync(HttpClient client, int step, Dictionary<string, string> form)
    {
        form.TryAdd("nav", "next");
        using var response = await IsolatedSaasHost.PostAsync(client, $"/Setup/Step/{step}", $"/Setup/Step/{step}", form);
        var body = response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadAsStringAsync() : "";
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"Adım {step} kaydedilmedi ({response.StatusCode}): {ErrorSummary(body)}");
        Assert.Equal($"/Setup/Step/{Math.Min(step + 1, 9)}", response.Headers.Location!.OriginalString);
    }

    public static string? TryInput(string html, string name)
    {
        var tag = Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase)
            .Select(m => m.Value).FirstOrDefault(t => Regex.IsMatch(t, $"\\bname=\"{Regex.Escape(name)}\""));
        return tag == null ? null : WebUtility.HtmlDecode(Regex.Match(tag, "\\bvalue=\"([^\"]*)\"").Groups[1].Value);
    }

    public static string ErrorSummary(string html)
    {
        var match = Regex.Match(html, "id=\"setup-errors\".*?</div>\\s*</div>", RegexOptions.Singleline);
        return match.Success ? WebUtility.HtmlDecode(Regex.Replace(match.Value, "<[^>]+>", " ")).Trim() : html.Length > 400 ? html[..400] : html;
    }
}
