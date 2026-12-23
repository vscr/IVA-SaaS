using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Infrastructure.Services.GoogleSheets;

public interface IGoogleSheetsTokenSource
{
    Task<string> TokenAsync(GoogleSheetsAccount account, CancellationToken ct);
}

/// <summary>Mevcut Auth paketi, yalnız türlenmiş servis hesabı: JSON token_uri/universe_domain hiçbir zaman kullanılmaz.</summary>
public sealed class GoogleSheetsTokenSource(Google.Apis.Http.IHttpClientFactory? factory = null) : IGoogleSheetsTokenSource
{
    public async Task<string> TokenAsync(GoogleSheetsAccount account, CancellationToken ct)
    {
        var initializer = new ServiceAccountCredential.Initializer(account.Email, "https://oauth2.googleapis.com/token")
        { Scopes = ["https://www.googleapis.com/auth/spreadsheets"], HttpClientFactory = factory ?? new GoogleSheetsOAuthFactory() }.FromPrivateKey(account.PrivateKey);
        using var key = initializer.Key;
        var credential = new ServiceAccountCredential(initializer);
        try { return await credential.GetAccessTokenForRequestAsync(cancellationToken: ct); }
        catch (Exception e) when (e is not OperationCanceledException) { throw new InvalidOperationException("GOOGLE_SHEETS_AUTH_FAILED"); }
        finally { credential.HttpClient.Dispose(); }
    }
}

/// <summary>Kitaplığın olası yönlendirme/yeniden denemeleri de sabit OAuth ucu dışına çıkamaz.</summary>
public sealed class GoogleSheetsOAuthFactory(Func<HttpMessageHandler>? createHandler = null) : Google.Apis.Http.HttpClientFactory
{
    protected override HttpMessageHandler CreateHandler(Google.Apis.Http.CreateHttpClientArgs args)
        => new OAuthEndpointGuard { InnerHandler = createHandler?.Invoke() ?? new HttpClientHandler { AllowAutoRedirect = false } };
    private sealed class OAuthEndpointGuard : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != "https://oauth2.googleapis.com/token")
                throw new InvalidOperationException("GOOGLE_SHEETS_AUTH_ENDPOINT_INVALID");
            return base.SendAsync(request, ct);
        }
    }
}

public sealed class GoogleSheetsClient(HttpClient http, TenantGoogleSheetsCredentialStore store, ISiteSettingService settings,
    IGoogleSheetsTokenSource tokens) : IGoogleSheetsClient
{
    private string? token;
    private string? spreadsheet;
    private async Task<JsonDocument> SendAsync(HttpMethod method, string suffix, object? body = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var configuration = await settings.GetAllAsync();
            if (configuration.GetValueOrDefault(GoogleSheetsSettingKeys.SyncEnabled) != "true") throw new InvalidOperationException();
            spreadsheet ??= configuration.GetValueOrDefault(GoogleSheetsSettingKeys.SpreadsheetId);
            if (string.IsNullOrWhiteSpace(spreadsheet)) throw new InvalidOperationException();
            var account = await store.ReadAsync(timeout.Token) ?? throw new InvalidOperationException();
            token ??= await tokens.TokenAsync(account, timeout.Token);
            using var request = new HttpRequestMessage(method, "https://sheets.googleapis.com/v4/spreadsheets/" +
                Uri.EscapeDataString(spreadsheet) + "/values" + suffix);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body != null) request.Content = JsonContent.Create(body);
            using var response = await http.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            token = null;
            // Uzak gövde, URI, JSON, token ve kitaplık istisna mesajı taşınmaz.
            throw new InvalidOperationException("GOOGLE_SHEETS_REQUEST_FAILED");
        }
    }
    private static string Quote(string tab) => "'" + tab.Replace("'", "''") + "'";
    public async Task<Dictionary<DateTime, int>> GetDateRowMapAsync(string tabName)
    {
        using var response = await SendAsync(HttpMethod.Get, "/" + Uri.EscapeDataString(Quote(tabName) + "!A1:A20000")
            + "?valueRenderOption=UNFORMATTED_VALUE&dateTimeRenderOption=SERIAL_NUMBER");
        var map = new Dictionary<DateTime, int>();
        if (!response.RootElement.TryGetProperty("values", out var values)) return map;
        var row = 0;
        foreach (var cells in values.EnumerateArray())
        {
            row++;
            if (cells.GetArrayLength() == 0 || !double.TryParse(cells[0].ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var serial)) continue;
            try { map.TryAdd(DateTime.FromOADate(serial).Date, row); } catch (ArgumentException) { }
        }
        return map;
    }
    public async Task<Dictionary<int, string>> GetColumnValuesAsync(string tabName, string columnLetter)
    {
        if (columnLetter != "A") throw new InvalidOperationException("GOOGLE_SHEETS_COLUMN_INVALID");
        using var response = await SendAsync(HttpMethod.Get, "/" + Uri.EscapeDataString(Quote(tabName) + "!A1:A20000") + "?valueRenderOption=FORMATTED_VALUE");
        var map = new Dictionary<int, string>();
        if (!response.RootElement.TryGetProperty("values", out var values)) return map;
        var row = 0;
        foreach (var cells in values.EnumerateArray())
        {
            row++;
            if (cells.GetArrayLength() > 0 && !string.IsNullOrWhiteSpace(cells[0].ToString())) map[row] = cells[0].ToString();
        }
        return map;
    }
    public async Task WriteRoomDaysAsync(string tabName, Dictionary<int, RoomDayRow> rowsByRowNumber)
    {
        if (rowsByRowNumber.Count == 0) return;
        var data = new List<object>();
        foreach (var (number, row) in rowsByRowNumber)
        {
            var columns = new[] { ("F", row.GuestName), ("G", row.GuestCount), ("N", row.Price), ("O", row.Paid),
                ("P", row.Currency), ("Q", row.PaymentMethod), ("S", row.Note), ("T", row.Id) };
            foreach (var (column, value) in columns)
                data.Add(new { range = Quote(tabName) + "!" + column + number, values = new[] { new[] { value } } });
        }
        using var result = await SendAsync(HttpMethod.Post, ":batchUpdate", new { valueInputOption = "USER_ENTERED", data });
    }
    public async Task WriteExpenseRowsAsync(string tabName, int startRow, IReadOnlyList<ExpenseRow> rows)
    {
        if (rows.Count == 0) return;
        var data = rows.Select((row, i) => new { range = Quote(tabName) + "!A" + (startRow + i) + ":E" + (startRow + i),
            values = new[] { new object[] { row.Date.ToString("dd.MM.yyyy"), row.Amount, row.Description, row.Category, "samplehouse" } } });
        using var result = await SendAsync(HttpMethod.Post, ":batchUpdate", new { valueInputOption = "USER_ENTERED", data });
    }
}
