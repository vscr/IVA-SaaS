using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Defne, 7 Kasım 2026: Channex property'sinde elle açılmış ve aynı başlığı taşıyan bir oda tipi varken IVA'nın oda tipi
// POST'u 422 aldı; önceki tip oluşturulmuş, senkron yarım kalmıştı. Artık çakışma hiçbir yazımdan önce yakalanır ve
// IVA'ya ait olmayan kayıt sahiplenilmez.
public sealed partial class ChannexIntegrationTests
{
    private static readonly string ForeignRoomTypeId = Guid.Parse("7a0d5c1e-2b3f-4c6d-8e9f-0a1b2c3d4e5f").ToString("D");

    [Fact]
    public async Task ContentSyncStopsBeforeAnyWriteWhenAForeignRoomTypeHasTheSameTitle()
    {
        await using var db = await DatabaseAsync();
        db.Rooms.Add(new Room { Id = 2, Name = "Jakuzili Bungalov Çınar", RoomCode = "102", Capacity = 4, BaseGuestCount = 2, BasePrice = 100, IsActive = true });
        await db.SaveChangesAsync();
        var handler = new ForeignTitleHandler("jakuzili bungalov çınar ");
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));

        Assert.Contains("\"Jakuzili Bungalov Çınar\" adlı bir oda tipi zaten var ve IVA'ya ait değil", error.Message);
        Assert.Equal(0, handler.Writes);
        var created = await db.ChannelRoomTypes.SingleAsync(t => t.Title == "Jakuzili Bungalov Çınar");
        Assert.Null(created.ExternalRoomTypeId);
        Assert.False(created.RoomTypeCreatePending);
        Assert.NotEqual(ForeignRoomTypeId, (await db.ChannelRoomTypes.SingleAsync(t => t.Code == "101")).ExternalRoomTypeId);
    }

    private sealed class ForeignTitleHandler(string? foreignTitle, bool includeOwned = true) : HttpMessageHandler
    {
        public int Writes { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (request.Method != HttpMethod.Get)
            {
                Writes++;
                throw new InvalidOperationException($"No write expected: {request.Method} {path}");
            }
            if (path == "properties/options")
                return Task.FromResult(Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } }));
            if (path == "room_types")
                {
                var rooms = new List<object>();
                if (includeOwned) rooms.Add(Room(RoomTypeId, "101 - Room 101", 2));
                if (foreignTitle != null) rooms.Add(Room(ForeignRoomTypeId, foreignTitle, 4));
                return Task.FromResult(Json(new { data = rooms, meta = new { total = rooms.Count } }));
            }
            if (path == "rate_plans")
                return Task.FromResult(Json(new { data = Array.Empty<object>(), meta = new { total = 0 } }));
            throw new InvalidOperationException($"Unexpected endpoint: {request.Method} {path}");
        }

        private static object Room(string id, string title, int adults) => new
        {
            id, attributes = new { title, count_of_rooms = 1, occ_adults = adults, room_kind = "room" },
            relationships = new { property = new { data = new { id = PropertyId } } }
        };
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }
}
