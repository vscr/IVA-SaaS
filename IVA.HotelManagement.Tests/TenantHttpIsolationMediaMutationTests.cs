using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImageMagick;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SiteMediaReplacementAndDeletionKeepOtherTenantSettingsAndFilesUnchanged()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "media-site-a");
        var b = await HotelAsync(host, "media-site-b");
        using var ca = host.Client(a.Host);
        using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email);
        await IsolatedSaasHost.LoginAsync(cb, b.Email);
        var token = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(ca, "/Admin/Branding"), "__RequestVerificationToken");
        var tokenB = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(cb, "/Admin/Branding"), "__RequestVerificationToken");
        var assets = new[] {
            (Action: "UploadBrandImage", Field: "photo", Key: "logo_url", Form: new Dictionary<string, string> { ["imageType"] = "logo" }),
            (Action: "UploadAboutImage", Field: "photo", Key: "about_image", Form: new Dictionary<string, string>()),
            (Action: "UploadHeroSlides", Field: "photos", Key: HeroSlides.SettingKey, Form: new Dictionary<string, string>())
        };
        var pathsA = new Dictionary<string, string>();
        var pathsB = new Dictionary<string, string>();
        var cache = new Dictionary<string, string[]>();
        foreach (var asset in assets)
        {
            foreach (var (client, hotel, csrf, color, paths) in new[] {
                (ca, a, token, MagickColors.Blue, pathsA), (cb, b, tokenB, MagickColors.Green, pathsB) })
            {
                using var uploaded = await UploadMediaAsync(client, "/Admin/Branding/" + asset.Action, asset.Field,
                    Png(color), asset.Form, csrf);
                Assert.Equal(HttpStatusCode.Redirect, uploaded.StatusCode);
                var value = await MediaSettingAsync(host, hotel.Id, asset.Key);
                var path = asset.Key == HeroSlides.SettingKey ? Assert.Single(HeroSlides.Parse(value)) : value!;
                Assert.StartsWith($"/uploads/tenants/{hotel.Id:N}/", path);
                paths[asset.Key] = path;
                cache[path] = await WarmMediaAsync(host, client, path);
                var foreign = hotel.Id == a.Id ? cb : ca;
                Assert.Equal(HttpStatusCode.NotFound, (await foreign.GetAsync(path)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await foreign.GetAsync(VariantUrl(path))).StatusCode);
            }
        }
        var before = await MediaMutationDigestAsync(host);
        foreach (var (action, form) in new[] {
            ("DeleteBrandImage", new Dictionary<string, string> { ["imageType"] = "logo" }),
            ("DeleteAboutImage", new Dictionary<string, string>()),
            ("DeleteHeroSlide", new Dictionary<string, string> { ["path"] = pathsA[HeroSlides.SettingKey] }) })
        {
            using var rejected = await ca.PostAsync("/Admin/SiteSettings/" + action, new FormUrlEncodedContent(form));
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        using (var foreignDelete = await MediaFormAsync(ca, "/Admin/Branding/DeleteHeroSlide", token,
            new() { ["path"] = pathsB[HeroSlides.SettingKey] })) Assert.Equal(HttpStatusCode.Redirect, foreignDelete.StatusCode);
        foreach (var asset in assets)
        {
            using var invalid = await UploadMediaAsync(ca, "/Admin/Branding/" + asset.Action, asset.Field,
                Png(MagickColors.Black), asset.Form, token, "rejected.exe");
            Assert.Equal(HttpStatusCode.Redirect, invalid.StatusCode);
        }
        await MembershipAndLoginAsync(host, a, ca, TenantRole.Staff);
        using (var denied = await MediaFormAsync(ca, "/Admin/SiteSettings/DeleteAboutImage", token, new())) AssertAccessDenied(denied);
        using (var denied = await UploadMediaAsync(ca, "/Admin/SiteSettings/UploadAboutImage", "photo",
            Png(MagickColors.Black), new(), token)) AssertAccessDenied(denied);
        await MembershipAndLoginAsync(host, a, ca, TenantRole.Owner);
        Assert.Equal(before, await MediaMutationDigestAsync(host));
        var bBefore = await MediaMutationDigestAsync(host, b.Id);
        var bFiles = await FileDigestsAsync(pathsB.Values.SelectMany(p => cache[p].Append(MediaPhysicalPath(host, p))));
        foreach (var asset in assets.Where(asset => asset.Key != HeroSlides.SettingKey))
        {
            var old = pathsA[asset.Key];
            using var replaced = await UploadMediaAsync(ca, "/Admin/Branding/" + asset.Action, asset.Field,
                Png(MagickColors.Red), asset.Form, token);
            Assert.Equal(HttpStatusCode.Redirect, replaced.StatusCode);
            var path = (await MediaSettingAsync(host, a.Id, asset.Key))!;
            Assert.NotEqual(old, path);
            Assert.False(File.Exists(MediaPhysicalPath(host, old)));
            Assert.All(cache[old], p => Assert.False(File.Exists(p)));
            Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync(VariantUrl(old))).StatusCode);
            pathsA[asset.Key] = path;
            cache[path] = await WarmMediaAsync(host, ca, path);
        }
        foreach (var (action, key, form) in new[] {
            ("DeleteBrandImage", "logo_url", new Dictionary<string, string> { ["imageType"] = "logo" }),
            ("DeleteAboutImage", "about_image", new Dictionary<string, string>()),
            ("DeleteHeroSlide", HeroSlides.SettingKey, new Dictionary<string, string> { ["path"] = pathsA[HeroSlides.SettingKey] }) })
        {
            using var deleted = await MediaFormAsync(ca, "/Admin/Branding/" + action, token, form);
            Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
            Assert.False(File.Exists(MediaPhysicalPath(host, pathsA[key])));
            Assert.All(cache[pathsA[key]], p => Assert.False(File.Exists(p)));
            Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync(VariantUrl(pathsA[key]))).StatusCode);
        }
        Assert.Null(await MediaSettingAsync(host, a.Id, "logo_url"));
        Assert.Null(await MediaSettingAsync(host, a.Id, "about_image"));
        Assert.Empty(HeroSlides.Parse(await MediaSettingAsync(host, a.Id, HeroSlides.SettingKey)));
        Assert.Equal(bBefore, await MediaMutationDigestAsync(host, b.Id));
        Assert.Equal(bFiles, await FileDigestsAsync(bFiles.Keys));
        await EvidenceAsync("media-site", new { tenants = 2, originalsUploadedViaHttp = 8, warmedVariants = 16,
            logoAboutAndHero = true, invalidReplacementNoMutation = true, ownReplacementAndDeletion = true,
            csrfAndStaffDenied = true, foreignHeroDeleteNoMutation = true, otherTenantSettingsAndFileDigestsUnchanged = true });
    }

    private static async Task<string?> MediaSettingAsync(IsolatedSaasHost host, Guid tenant, string key)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SiteSettings.IgnoreQueryFilters()
            .Where(s => s.TenantId == tenant && s.Key == key).Select(s => s.Value).SingleOrDefaultAsync();
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoomMediaUploadDeleteAndCoverPromotionPreserveOtherTenantFilesAndVariants()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "media-write-a");
        var b = await HotelAsync(host, "media-write-b");
        using var ca = host.Client(a.Host);
        using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email);
        await IsolatedSaasHost.LoginAsync(cb, b.Email);
        var token = await MediaTokenAsync(ca, a.Room);
        var tokenB = await MediaTokenAsync(cb, b.Room);
        await UploadRoomAsync(ca, a.Room, token, MagickColors.Blue);
        await UploadRoomAsync(ca, a.Room, token, MagickColors.Red);
        await UploadRoomAsync(cb, b.Room, tokenB, MagickColors.Green);
        var imagesA = await RoomMediaAsync(host, a);
        var imageB = Assert.Single(await RoomMediaAsync(host, b));
        Assert.Equal(2, imagesA.Count);
        Assert.True(imagesA[0].IsCover);
        Assert.False(imagesA[1].IsCover);
        Assert.Equal(imagesA[0].FilePath, await CoverPathAsync(host, a));
        foreach (var image in imagesA.Append(imageB))
        {
            var hotel = image.TenantId == a.Id ? a : b;
            Assert.StartsWith($"/uploads/tenants/{hotel.Id:N}/rooms/{hotel.Room}/", image.FilePath);
            Assert.NotEqual("same-name.png", image.FileName);
        }
        var variants = new Dictionary<int, string[]>();
        foreach (var (image, own, foreign) in imagesA.Select(i => (i, ca, cb)).Append((imageB, cb, ca)))
        {
            variants[image.Id] = await WarmMediaAsync(host, own, image.FilePath);
            Assert.Equal(HttpStatusCode.NotFound, (await foreign.GetAsync(image.FilePath)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await foreign.GetAsync(VariantUrl(image.FilePath))).StatusCode);
        }
        var before = await MediaMutationDigestAsync(host);
        using (var noCsrf = await UploadMediaAsync(ca, "/Admin/RoomManagement/UploadImages", "photos", Png(MagickColors.Black),
            new() { ["roomId"] = a.Room.ToString() }, null)) Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using (var wrongCsrf = await UploadMediaAsync(ca, "/Admin/RoomManagement/UploadImages", "photos", Png(MagickColors.Black),
            new() { ["roomId"] = a.Room.ToString() }, token + "invalid")) Assert.Equal(HttpStatusCode.BadRequest, wrongCsrf.StatusCode);
        using (var noCsrfDelete = await ca.PostAsync($"/Admin/RoomManagement/DeleteImage/{imagesA[0].Id}",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["roomId"] = a.Room.ToString() })))
            Assert.Equal(HttpStatusCode.BadRequest, noCsrfDelete.StatusCode);
        using (var foreignUpload = await UploadMediaAsync(ca, "/Admin/RoomManagement/UploadImages", "photos", Png(MagickColors.Black),
            new() { ["roomId"] = b.Room.ToString() }, token)) Assert.Equal(HttpStatusCode.Redirect, foreignUpload.StatusCode);
        using (var foreignDelete = await MediaFormAsync(ca, $"/Admin/RoomManagement/DeleteImage/{imageB.Id}", token,
            new() { ["roomId"] = a.Room.ToString() })) Assert.Equal(HttpStatusCode.Redirect, foreignDelete.StatusCode);
        using (var foreignCover = await MediaFormAsync(ca, $"/Admin/RoomManagement/SetCover/{imageB.Id}", token,
            new() { ["roomId"] = a.Room.ToString() })) Assert.Equal(HttpStatusCode.Redirect, foreignCover.StatusCode);
        using var anonymous = host.Client(a.Host);
        using (var denied = await UploadMediaAsync(anonymous, "/Admin/RoomManagement/UploadImages", "photos", Png(MagickColors.Black),
            new() { ["roomId"] = a.Room.ToString() }, token)) AssertLoginChallenge(denied);
        await MembershipAndLoginAsync(host, a, ca, TenantRole.Staff);
        using (var denied = await UploadMediaAsync(ca, "/Admin/RoomManagement/UploadImages", "photos", Png(MagickColors.Black),
            new() { ["roomId"] = a.Room.ToString() }, token)) AssertAccessDenied(denied);
        using (var denied = await MediaFormAsync(ca, $"/Admin/RoomManagement/DeleteImage/{imagesA[0].Id}", token,
            new() { ["roomId"] = a.Room.ToString() })) AssertAccessDenied(denied);
        await MembershipAndLoginAsync(host, a, ca, TenantRole.Owner);
        Assert.Equal(before, await MediaMutationDigestAsync(host));

        var bBefore = await MediaMutationDigestAsync(host, b.Id);
        var bFiles = await FileDigestsAsync(variants[imageB.Id].Append(MediaPhysicalPath(host, imageB.FilePath)));
        for (var index = 0; index < imagesA.Count; index++)
        {
            var image = imagesA[index];
            var concurrentReads = Enumerable.Range(0, 8).Select(_ => ca.GetAsync(VariantUrl(image.FilePath))).ToArray();
            using (var removed = await MediaFormAsync(ca, $"/Admin/RoomManagement/DeleteImage/{image.Id}", token,
                new() { ["roomId"] = a.Room.ToString() })) Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
            foreach (var read in await Task.WhenAll(concurrentReads))
            {
                using (read)
                {
                    Assert.Contains(read.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound });
                    if (read.IsSuccessStatusCode)
                    {
                        using var decoded = new MagickImage(await read.Content.ReadAsByteArrayAsync());
                        Assert.Equal((uint)240, decoded.Width);
                    }
                }
            }
            Assert.False(File.Exists(MediaPhysicalPath(host, image.FilePath)));
            Assert.All(variants[image.Id], path => Assert.False(File.Exists(path)));
            Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync(image.FilePath)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync(VariantUrl(image.FilePath))).StatusCode);
            var remaining = await RoomMediaAsync(host, a);
            Assert.Equal(imagesA.Count - index - 1, remaining.Count);
            Assert.Equal(index == 0 ? imagesA[1].FilePath : null, await CoverPathAsync(host, a));
            if (remaining.Count > 0) Assert.True(Assert.Single(remaining).IsCover);
            Assert.Equal(bBefore, await MediaMutationDigestAsync(host, b.Id));
            Assert.Equal(bFiles, await FileDigestsAsync(bFiles.Keys));
        }
        using (var removed = await MediaFormAsync(cb, $"/Admin/RoomManagement/DeleteImage/{imageB.Id}", tokenB,
            new() { ["roomId"] = b.Room.ToString() })) Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
        Assert.Empty(await RoomMediaAsync(host, b));
        Assert.Null(await CoverPathAsync(host, b));
        Assert.Empty(VariantFiles(host));
        Assert.Empty(Directory.GetFiles(Path.Combine(host.UploadsPath, "tenants"), "*", SearchOption.AllDirectories));
        await EvidenceAsync("media-mutations", new { tenants = 2, originalsUploadedViaHttp = 3, warmedVariants = 6,
            crossTenantUploadDeleteAndCoverNoMutation = true, anonymousAndStaffDenied = true, csrfEnforced = true,
            coverPromotionAndFinalClear = true, sourceAndPrivateVariantsDeleted = true, otherTenantDigestsUnchanged = true,
            concurrentVariantReadsDuringDeleteAreCompleteOrNotFound = true });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoomMediaJsonMetadataRequiresCsrfAndDoesNotChangeForeignImages()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "media-json-a");
        var b = await HotelAsync(host, "media-json-b");
        using var ca = host.Client(a.Host);
        using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email);
        await IsolatedSaasHost.LoginAsync(cb, b.Email);
        var token = await MediaTokenAsync(ca, a.Room);
        await UploadRoomAsync(ca, a.Room, token, MagickColors.Blue);
        await UploadRoomAsync(ca, a.Room, token, MagickColors.Red);
        await UploadRoomAsync(cb, b.Room, await MediaTokenAsync(cb, b.Room), MagickColors.Green);
        var own = await RoomMediaAsync(host, a);
        var foreign = Assert.Single(await RoomMediaAsync(host, b));
        var before = await MediaMutationDigestAsync(host);
        foreach (var suppliedToken in new string?[] { null, token + "invalid" })
        {
            using var alt = await MediaJsonAsync(ca, "/Admin/RoomManagement/UpdateAltText", new { imageId = own[0].Id, altText = "Rejected" }, suppliedToken);
            Assert.Equal(HttpStatusCode.BadRequest, alt.StatusCode);
            using var order = await MediaJsonAsync(ca, "/Admin/RoomManagement/ReorderImages", new { roomId = a.Room, imageIds = own.Select(i => i.Id).Reverse().ToArray() }, suppliedToken);
            Assert.Equal(HttpStatusCode.BadRequest, order.StatusCode);
        }
        Assert.Equal(before, await MediaMutationDigestAsync(host));
        var foreignBefore = await MediaMutationDigestAsync(host, b.Id);
        using (var alt = await MediaJsonAsync(ca, "/Admin/RoomManagement/UpdateAltText", new { imageId = foreign.Id, altText = "Rejected" }, token))
            await AssertSuccessAsync(alt, false);
        // Existing reorder semantics ignore IDs outside the tenant/room selection; assert persisted state, not success text.
        using (var order = await MediaJsonAsync(ca, "/Admin/RoomManagement/ReorderImages", new { roomId = b.Room, imageIds = new[] { foreign.Id } }, token))
            await AssertSuccessAsync(order, true);
        Assert.Equal(before, await MediaMutationDigestAsync(host));
        using (var alt = await MediaJsonAsync(ca, "/Admin/RoomManagement/UpdateAltText", new { imageId = own[0].Id, altText = "Synthetic accessible room" }, token))
            await AssertSuccessAsync(alt, true);
        using (var order = await MediaJsonAsync(ca, "/Admin/RoomManagement/ReorderImages", new { roomId = a.Room, imageIds = own.Select(i => i.Id).Reverse().ToArray() }, token))
            await AssertSuccessAsync(order, true);
        var updated = await RoomMediaAsync(host, a);
        Assert.Equal(own[1].Id, updated[0].Id);
        Assert.Equal("Synthetic accessible room", updated.Single(i => i.Id == own[0].Id).AltText);
        Assert.Equal(foreignBefore, await MediaMutationDigestAsync(host, b.Id));
        await EvidenceAsync("media-json", new { tenants = 2, metadataAndOrderCsrfEnforced = true,
            validHeaderAccepted = true, ownAltAndOrderPersisted = true, foreignAltDeniedAndOrderNoMutation = true });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GuestRoomCardsServeEveryPublishedImageVariant()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await HotelAsync(host, "media-room-cards");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        await UploadRoomAsync(owner, hotel.Room, await MediaTokenAsync(owner, hotel.Room), MagickColors.SeaGreen);
        var source = Assert.Single(await RoomMediaAsync(host, hotel)).FilePath;

        using var guest = host.Client(hotel.Host);
        foreach (var path in new[] { "/", "/Room" })
        {
            var page = await IsolatedSaasHost.PageAsync(guest, path);
            var image = Assert.Single(Regex.Matches(page, @"<img\b[^>]*\bdata-card-image\b[^>]*>")).Value;
            var src = WebUtility.HtmlDecode(Regex.Match(image, "\\ssrc=\"([^\"]+)\"").Groups[1].Value);
            var srcset = WebUtility.HtmlDecode(Regex.Match(image, "\\ssrcset=\"([^\"]+)\"").Groups[1].Value);
            await AssertRoomCardImagesAsync(guest, source, src, srcset, expectedCandidates: 3);
        }

        var day = DateTime.Today.AddDays(30);
        using var search = JsonDocument.Parse(await guest.GetStringAsync(
            $"/Reservation/SearchRooms?checkIn={day:yyyy-MM-dd}&checkOut={day.AddDays(2):yyyy-MM-dd}&guestCount=2"));
        var card = Assert.Single(search.RootElement.GetProperty("singleRooms").EnumerateArray());
        var cardImage = card.GetProperty("image");
        await AssertRoomCardImagesAsync(guest, source, cardImage.GetProperty("src").GetString()!,
            cardImage.GetProperty("srcset").GetString()!, expectedCandidates: 2);
    }

    private static async Task AssertRoomCardImagesAsync(HttpClient guest, string source, string src, string srcset,
        int expectedCandidates)
    {
        var candidates = srcset.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(candidate => candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]).ToArray();
        Assert.Equal(expectedCandidates, candidates.Length);
        foreach (var url in candidates.Prepend(src).Distinct())
        {
            Assert.StartsWith("/media/image?", url);
            var query = QueryHelpers.ParseQuery(new Uri(guest.BaseAddress!, url).Query);
            Assert.Equal(source, query["path"].ToString());
            var width = uint.Parse(query["width"].ToString());
            var height = uint.Parse(query["height"].ToString());
            using var response = await guest.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
            using var decoded = new MagickImage(await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(width, decoded.Width);
            Assert.Equal(height, decoded.Height);
        }
    }

    private static void AssertAccessDenied(HttpResponseMessage response)
    { Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Contains("AccessDenied", response.Headers.Location!.OriginalString); }

    private static byte[] Png(MagickColor color)
    { using var image = new MagickImage(color, 640, 480); return image.ToByteArray(MagickFormat.Png); }

    private static string MediaPhysicalPath(IsolatedSaasHost host, string url) =>
        Path.Combine(host.UploadsPath, url["/uploads/".Length..].Replace('/', Path.DirectorySeparatorChar));

    private static string VariantUrl(string path, int width = 240, int height = 180) =>
        $"/media/image?path={Uri.EscapeDataString(path)}&width={width}&height={height}";

    private static string[] VariantFiles(IsolatedSaasHost host) => Directory.Exists(Path.Combine(host.UploadsPath, ".variants"))
        ? Directory.GetFiles(Path.Combine(host.UploadsPath, ".variants"), "*.webp", SearchOption.AllDirectories) : [];

    private static async Task<string[]> WarmMediaAsync(IsolatedSaasHost host, HttpClient client, string path)
    {
        var original = await client.GetByteArrayAsync(path);
        Assert.Equal(await File.ReadAllBytesAsync(MediaPhysicalPath(host, path)), original);
        var before = VariantFiles(host);
        foreach (var (width, height) in new[] { (240, 180), (480, 320) })
        {
            var bytes = await client.GetByteArrayAsync(VariantUrl(path, width, height));
            using var decoded = new MagickImage(bytes);
            Assert.Equal((uint)width, decoded.Width);
            Assert.Equal((uint)height, decoded.Height);
            Assert.Equal(bytes, await client.GetByteArrayAsync(VariantUrl(path, width, height)));
            using var range = new HttpRequestMessage(HttpMethod.Get, VariantUrl(path, width, height));
            range.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 15);
            using var partial = await client.SendAsync(range);
            Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
            Assert.Equal(bytes[..16], await partial.Content.ReadAsByteArrayAsync());
            Assert.NotNull(partial.Content.Headers.LastModified);
            Assert.True(partial.Headers.CacheControl?.Public);
            Assert.Equal("nosniff", Assert.Single(partial.Headers.GetValues("X-Content-Type-Options")));
        }
        var added = VariantFiles(host).Except(before).ToArray();
        Assert.Equal(2, added.Length);
        return added;
    }

    private static async Task<string> MediaTokenAsync(HttpClient client, int room) =>
        IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, $"/Admin/RoomManagement/Images/{room}"), "__RequestVerificationToken");

    private static async Task UploadRoomAsync(HttpClient client, int room, string token, MagickColor color)
    {
        using var response = await UploadMediaAsync(client, "/Admin/RoomManagement/UploadImages", "photos", Png(color),
            new() { ["roomId"] = room.ToString() }, token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private static async Task<HttpResponseMessage> UploadMediaAsync(HttpClient client, string action, string field,
        byte[] bytes, Dictionary<string, string> form, string? token, string fileName = "same-name.png")
    {
        using var body = new MultipartFormDataContent();
        foreach (var entry in form) body.Add(new StringContent(entry.Value), entry.Key);
        if (token != null) body.Add(new StringContent(token), "__RequestVerificationToken");
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new("image/png");
        body.Add(file, field, fileName);
        return await client.PostAsync(action, body);
    }

    private static async Task<HttpResponseMessage> MediaFormAsync(HttpClient client, string action, string token, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = token;
        return await client.PostAsync(action, new FormUrlEncodedContent(form));
    }

    private static async Task<HttpResponseMessage> MediaJsonAsync(HttpClient client, string action, object body, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = JsonContent.Create(body) };
        if (token != null) request.Headers.Add("RequestVerificationToken", token);
        return await client.SendAsync(request);
    }

    private static async Task<List<RoomImage>> RoomMediaAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomImages.IgnoreQueryFilters()
            .AsNoTracking().Where(i => i.TenantId == hotel.Id && i.RoomId == hotel.Room).OrderBy(i => i.DisplayOrder).ToListAsync();
    }

    private static async Task<string?> CoverPathAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Rooms.IgnoreQueryFilters()
            .Where(r => r.Id == hotel.Room && r.TenantId == hotel.Id).Select(r => r.ImageUrl).SingleAsync();
    }

    private static async Task<SortedDictionary<string, string>> FileDigestsAsync(IEnumerable<string> paths)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paths) result[path] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
        return result;
    }

    private static async Task<string> MediaMutationDigestAsync(IsolatedSaasHost host, Guid? tenant = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var images = await db.RoomImages.IgnoreQueryFilters().AsNoTracking().Where(i => !tenant.HasValue || i.TenantId == tenant)
            .OrderBy(i => i.Id).Select(i => new { i.Id, i.TenantId, i.RoomId, i.FilePath, i.FileName, i.AltText, i.IsCover, i.DisplayOrder, i.FileSize, i.UpdatedAt }).ToListAsync();
        var rooms = await db.Rooms.IgnoreQueryFilters().AsNoTracking().Where(r => !tenant.HasValue || r.TenantId == tenant)
            .OrderBy(r => r.Id).Select(r => new { r.Id, r.TenantId, r.ImageUrl, r.UpdatedAt }).ToListAsync();
        var keys = new[] { "logo_url", "favicon_url", "about_image", HeroSlides.SettingKey, HeroSlides.LegacyKey };
        var settings = await db.SiteSettings.IgnoreQueryFilters().AsNoTracking().Where(s => (!tenant.HasValue || s.TenantId == tenant) && keys.Contains(s.Key))
            .OrderBy(s => s.TenantId).ThenBy(s => s.Key).Select(s => new { s.TenantId, s.Key, s.Value, s.UpdatedAt }).ToListAsync();
        // Original/cache files are byte-checked separately for a selected tenant (opaque private cache names).
        var files = tenant.HasValue ? null : await FileDigestsAsync(Directory.GetFiles(host.UploadsPath, "*", SearchOption.AllDirectories));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { images, rooms, settings, files }))));
    }
}
