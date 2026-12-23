using System.Net;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Channex 422 yanıtındaki hangi alanın reddedildiği, tahmine gerek kalmadan panelde ve logda görünür; ama yalnız alan yolu
// ve kısa, güvenli mesaj: tırnak içi değerler, ASCII dışı karakterler, uzun metin ve geçersiz alan adları atılır.
public sealed class ChannexValidationDetailsTests
{
    [Fact]
    public async Task Validation_error_reports_field_and_short_message_only()
    {
        var body = """
            {"errors":{"code":"validation_error","title":"Validation Error","details":{
              "title":["has already been taken \"Jakuzili Bungalov Çınar\""],
              "default_occupancy":["must be less than or equal to 4"],
              "bad field!":["ignored"],
              "occ_adults":["Misafir Öykü <secret@example.test> 05321234567 değer ' x '"],
              "count_of_rooms":["fifth field is cut"],
              "room_kind":["sixth"]
            }}}
            """;
        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => Send(HttpStatusCode.UnprocessableEntity, body));

        Assert.Equal("validation_error", error.Code);
        Assert.Equal(422, error.HttpStatus);
        Assert.True(error.IsKnownRejected);
        Assert.Equal("title: has already been taken …; default_occupancy: must be less than or equal to 4; " +
            "occ_adults: Misafir yk … … de er …; count_of_rooms: fifth field is cut", error.Details);
        Assert.StartsWith("Channex HTTP 422 (validation_error: title: has already been taken …;", error.Message);
        Assert.DoesNotContain("Jakuzili", error.Message);
        Assert.DoesNotContain("@", error.Message);
        Assert.DoesNotContain("secret", error.Message);
        Assert.DoesNotContain("5321234567", error.Message);
        Assert.DoesNotContain("room_kind", error.Message);
    }

    [Theory]
    [InlineData("""{"errors":{"code":"validation_error","title":"Validation Error"}}""")]
    [InlineData("""{"errors":{"code":"validation_error","details":[]}}""")]
    [InlineData("not json")]
    public async Task Without_details_the_message_is_unchanged(string body)
    {
        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => Send(HttpStatusCode.UnprocessableEntity, body));
        Assert.Null(error.Details);
        Assert.EndsWith("). API erişimini ve gönderilen alanları kontrol edin.", error.Message);
        Assert.Matches(@"^Channex HTTP 422 \((validation_error|api_error)\)\.", error.Message);
    }

    [Fact]
    public async Task Details_are_capped()
    {
        var longMessage = new string('a', 500);
        var body = "{\"errors\":{\"code\":\"validation_error\",\"details\":{" +
            string.Join(",", Enumerable.Range(1, 4).Select(i => $"\"field_{i}\":[\"{longMessage}\"]")) + "}}}";
        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => Send(HttpStatusCode.UnprocessableEntity, body));
        Assert.Equal(240, error.Details!.Length);
    }

    private static async Task Send(HttpStatusCode status, string body)
    {
        using var http = new HttpClient(new FixedHandler(status, body));
        await new ChannexStagingClient(http).SendAsync(ChannexEnvironment.Staging, HttpMethod.Post, "room_types", "test-key", new { room_type = new { } }, default);
    }

    private sealed class FixedHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
