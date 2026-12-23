using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>Kurulum sihirbazı yardımcıları ve aynı teslimdeki W-02/W-03 düzeltmeleri (docs/SETUP_WIZARD_REDESIGN.md).</summary>
public sealed class SetupWizardHelpersTests
{
    // ---------------------------------------------------------------- site dilleri

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(",,")]
    public void SiteLanguagesWithoutSettingHaveNoRestriction(string? value)
    {
        var allowed = SiteLanguages.Parse(value);
        Assert.Null(allowed);
        Assert.True(SiteLanguages.Allows(allowed, "ar", isDefault: false));
    }

    [Fact]
    public void SiteLanguagesRestrictNonDefaultLanguagesButNeverTheDefault()
    {
        var allowed = SiteLanguages.Parse(" TR, en ,<script>");
        Assert.NotNull(allowed);
        Assert.True(SiteLanguages.Allows(allowed, "en", false));
        Assert.False(SiteLanguages.Allows(allowed, "ar", false));
        Assert.True(SiteLanguages.Allows(SiteLanguages.Parse("en"), "tr", isDefault: true));
        Assert.Equal("tr,en", SiteLanguages.Serialize("tr", ["EN", "tr", " en "]));
        Assert.Equal("tr", SiteLanguages.Serialize("tr", []));
    }

    // ---------------------------------------------------------------- yayın kapısı

    [Theory]
    [InlineData(null, null, false)]       // kurulum bitmedi
    [InlineData("false", null, false)]
    [InlineData("true", null, true)]      // eski kurulumlu otel: yayın anahtarı yok, site açık kalır
    [InlineData("true", "true", true)]
    [InlineData("true", "false", false)]  // "paneli aç, sonra yayınla"
    [InlineData("TRUE", " False ", false)]
    public void PublicSiteOpensOnlyAfterSetupAndUnlessExplicitlyUnpublished(string? completed, string? published, bool open) =>
        Assert.Equal(open, SitePublication.IsPublicOpen(completed, published));

    // ---------------------------------------------------------------- sihirbaz durumu

    [Fact]
    public void WizardStateResumesAtFirstUnfinishedStepAndCannotSkipAhead()
    {
        var state = SetupWizardState.Parse(null);
        Assert.Equal(1, state.CurrentStep);
        Assert.True(state.CanOpen(1));
        Assert.False(state.CanOpen(2));

        state.MarkDone(1);
        state.MarkDone(2);
        state.MarkDone(4);
        Assert.Equal(3, state.CurrentStep);
        Assert.True(state.CanOpen(3));
        Assert.False(state.CanOpen(5));
        Assert.False(state.AllStepsBeforeSummaryDone);

        foreach (var step in new[] { 3, 5, 6, 7, 8 }) state.MarkDone(step);
        Assert.True(state.AllStepsBeforeSummaryDone);
        Assert.Equal(SetupWizardState.LastStep, state.CurrentStep);
        Assert.False(state.CanOpen(10));
        Assert.False(state.CanOpen(0));
    }

    [Fact]
    public void WizardStateRoundTripsAndToleratesDamagedJson()
    {
        var state = new SetupWizardState { RoomTypeIds = [7, 9] };
        state.MarkDone(2);
        state.MarkDone(1);
        state.MarkDone(1);
        var restored = SetupWizardState.Parse(state.Serialize());
        Assert.Equal([1, 2], restored.Done);
        Assert.Equal([7, 9], restored.RoomTypeIds);

        Assert.Empty(SetupWizardState.Parse("{not json").Done);
        var cleaned = SetupWizardState.Parse("{\"v\":2,\"done\":[99,3,3,-1],\"roomTypeIds\":[0,5,5]}");
        Assert.Equal([3], cleaned.Done);
        Assert.Equal([5], cleaned.RoomTypeIds);
        Assert.Equal([6, 7, 8], SetupWizardState.SkippableSteps.Order());
    }

    // ---------------------------------------------------------------- oda adı ve kodu önerileri

    [Theory]
    [InlineData(BusinessTypes.Hotel, "Standart Oda", "", 101)]
    [InlineData(BusinessTypes.Bungalow, "Bungalov", "B", 1)]
    [InlineData(BusinessTypes.Villa, "Villa", "V", 1)]
    [InlineData(BusinessTypes.Apart, "Apart Daire", "A", 1)]
    [InlineData("unknown", "Oda", "", 1)]
    public void RoomNamingFollowsBusinessType(string type, string name, string prefix, int first)
    {
        var naming = SetupDefaults.ForBusinessType(type);
        Assert.Equal(name, naming.TypeName);
        Assert.Equal(prefix, naming.CodePrefix);
        Assert.Equal(first, naming.FirstNumber);
    }

    [Fact]
    public void GeneratedRoomCodesSkipUsedCodesAndRejectInvalidPrefix()
    {
        Assert.Equal(["B1", "B3", "B4"], SetupDefaults.GenerateCodes("B", 1, 3, ["b2"]));
        Assert.Equal(["101", "102"], SetupDefaults.GenerateCodes(null, 101, 2, []));
        Assert.Equal(["1", "2"], SetupDefaults.GenerateCodes("Ö/", 1, 2, []));
        Assert.Equal("Bungalov 3", SetupDefaults.RoomName(" Bungalov ", 3));
    }

    // ---------------------------------------------------------------- "her birim ayrı" (2. adım)

    [Theory]
    [InlineData(BusinessTypes.Bungalow, true)]
    [InlineData(BusinessTypes.Villa, true)]
    [InlineData(BusinessTypes.Apart, true)]
    [InlineData(BusinessTypes.BoutiqueHotel, true)]
    [InlineData("bungalow", true)]
    [InlineData(BusinessTypes.Hotel, false)]
    [InlineData(BusinessTypes.Resort, false)]
    [InlineData(BusinessTypes.Pension, false)]
    [InlineData(BusinessTypes.Hostel, false)]
    [InlineData(null, false)]
    public void UnitEntryIsTheDefaultForPropertiesWhoseUnitsDiffer(string? type, bool units) =>
        Assert.Equal(units, SetupDefaults.PrefersUnits(type));

    [Fact]
    public void NextUnitNameContinuesTheNumberingAndNeverRepeatsAName()
    {
        Assert.Equal("Bungalov 1", SetupDefaults.NextUnitName(BusinessTypes.Bungalow, []));
        Assert.Equal("Bungalov 4", SetupDefaults.NextUnitName(BusinessTypes.Bungalow, ["Bungalov 1", "bungalov 3", "Çam Evi", null, " "]));
        Assert.Equal("Villa 2", SetupDefaults.NextUnitName(BusinessTypes.Villa, ["Villa 1"]));
        Assert.Equal("Daire 1", SetupDefaults.NextUnitName(BusinessTypes.Apart, ["Daire A"]));
        Assert.Equal("Oda 2", SetupDefaults.NextUnitName(BusinessTypes.BoutiqueHotel, ["Oda 1"]));
        Assert.Equal("Oda 1", SetupDefaults.NextUnitName(null, ["Oda -1"]));
    }

    [Fact]
    public void WizardStateRemembersTheRoomEntryModeAndDropsUnknownValues()
    {
        var state = new SetupWizardState { RoomsMode = SetupWizardState.UnitsMode };
        Assert.Equal(SetupWizardState.UnitsMode, SetupWizardState.Parse(state.Serialize()).RoomsMode);
        Assert.DoesNotContain("roomsMode", new SetupWizardState().Serialize());
        Assert.Null(SetupWizardState.Parse("{\"v\":2,\"roomsMode\":\"<x>\"}").RoomsMode);
        Assert.Equal(SetupWizardState.TypesMode, SetupWizardState.Parse("{\"roomsMode\":\"types\"}").RoomsMode);
    }

    private static string SetupView(string name) => File.ReadAllText(Path.Combine(IsolatedSaasHost.FindRepository(),
        "IVA.HotelManagement.Web", "Views", "Setup", name));

    [Fact]
    public void RulesStepShowsBasicTimesFirstAndCollapsesTheLessCommonRules()
    {
        var view = SetupView("Step4.cshtml");
        var times = view.IndexOf("id=\"setup-basic-times\"", StringComparison.Ordinal);
        var checkIn = view.IndexOf("name=\"CheckInTime\"", StringComparison.Ordinal);
        var checkOut = view.IndexOf("name=\"CheckOutTime\"", StringComparison.Ordinal);
        var pets = view.IndexOf("name=\"PetsPolicy\"", StringComparison.Ordinal);
        var more = view.IndexOf("<details class=\"card setup-card setup-more\" id=\"setup-more-rules\" open=\"@moreOpen\">", StringComparison.Ordinal);
        Assert.True(times >= 0 && times < checkIn && checkIn < checkOut && checkOut < pets, "Giriş/çıkış saati ilk kartta olmalı.");
        Assert.True(more > pets, "Diğer kurallar en sonda, kapalı bölümde olmalı.");
        Assert.Contains("Diğer kurallar", view[more..]);
        foreach (var field in new[] { "name=\"IdentityRequired\"", "name=\"NoShowMaxNights\"", "name=\"CancellationNote\"", "Model.ChildBands" })
            Assert.True(view.IndexOf(field, more, StringComparison.Ordinal) > more, field + " Diğer kurallar içinde olmalı.");
        // Zorunlu alanlar ve vergi onayı kapalı bölümde değil.
        foreach (var field in new[] { "name=\"PetsPolicy\"", "name=\"SmokingPolicy\"", "name=\"RatesConfirmed\"", "name=\"FreeCancellationDays\"", "name=\"PrepaymentNights\"" })
            Assert.True(view.IndexOf(field, StringComparison.Ordinal) < more, field + " açık bölümde olmalı.");
    }

    [Fact]
    public void RoomsStepOffersBothEntryModesInOneFormWithAntiforgery()
    {
        var view = SetupView("Step2.cshtml");
        Assert.Contains("@Html.AntiForgeryToken()", view);
        Assert.Contains("id=\"mode-units\"", view);
        Assert.Contains("id=\"mode-types\"", view);
        Assert.Contains("data-mode-section=\"units\"", view);
        Assert.Contains("data-mode-section=\"types\"", view);
        Assert.Contains("value=\"addunit\"", view);
        Assert.Contains("value=\"fillunits\"", view);
        Assert.Contains("value=\"addtype\"", view);
        Assert.Contains("src=\"~/js/pages/setup-rooms.js\" asp-append-version=\"true\"", view);
        // Enter tuşu "birim ekle"yi değil kaydetmeyi tetiklesin: formun ilk gönder düğmesi "next".
        var firstSubmit = view.IndexOf("type=\"submit\"", StringComparison.Ordinal);
        Assert.Contains("value=\"next\"", view.Substring(firstSubmit, 80));
    }

    // ---------------------------------------------------------------- IBAN

    [Theory]
    [InlineData(SetupWizardDriver.ValidIban, null)]
    [InlineData("tr40 0006 2000 0000 0000 0000 01", null)]
    [InlineData("TR000000000000000000000001", "IBAN sağlama hanesi tutmuyor; lütfen kontrol edin.")]
    [InlineData("TR40000620000000000000001", "Türkiye IBAN'ı TR ile başlayıp 24 rakamla devam etmelidir.")]
    [InlineData("TR4000062000000000000000A1", "Türkiye IBAN'ı TR ile başlayıp 24 rakamla devam etmelidir.")]
    [InlineData("", "IBAN zorunludur.")]
    [InlineData("12345", "IBAN biçimi geçersiz.")]
    [InlineData("DE89370400440532013000", null)]
    public void IbanIsValidatedWithChecksum(string iban, string? error) => Assert.Equal(error, IbanRules.Validate(iban));

    [Fact]
    public void IbanIsStoredInReadableGroups() =>
        Assert.Equal(SetupWizardDriver.ValidIbanFormatted, IbanRules.Format(" tr40-0006 2000000000000000 01 "));

    // ---------------------------------------------------------------- yayın kontrol listesi

    private static PublishReadinessSnapshot ReadySnapshot() => new()
    {
        BusinessName = "Synthetic", BusinessTypeValid = true, HasContact = true, HasAddress = true,
        RoomTypesWithActiveRooms = 1, ActiveRooms = 2, ActiveRoomsWithoutPrice = 0, RulesConfirmed = true,
        OfflinePaymentMethods = [PaymentMethods.BankTransfer], HasCompanyTitle = true
    };

    [Fact]
    public void ReadinessAllowsPublishWhenEveryRequiredItemIsDoneEvenWithoutRecommendations()
    {
        var result = PublishReadiness.Evaluate(ReadySnapshot());
        Assert.True(result.CanPublish);
        Assert.Equal(["business", "rooms", "prices", "rules", "payment", "languages", "legal"], result.Required.Select(i => i.Key));
        Assert.Contains(result.Recommended, i => i.Key == "hero" && !i.Ok);
        Assert.All(result.Required, i => Assert.StartsWith("/Setup/Step/", i.Link));
        Assert.All(PublishReadiness.Evaluate(ReadySnapshot() with { SetupCompleted = true }).Required,
            i => Assert.StartsWith("/Admin/", i.Link));
    }

    [Theory]
    [InlineData("business")]
    [InlineData("rooms")]
    [InlineData("prices")]
    [InlineData("rules")]
    [InlineData("payment")]
    [InlineData("languages")]
    [InlineData("legal")]
    public void EachMissingRequiredItemBlocksPublishing(string key)
    {
        var s = ReadySnapshot();
        s = key switch
        {
            "business" => s with { HasAddress = false },
            "rooms" => s with { RoomTypesWithActiveRooms = 0 },
            "prices" => s with { ActiveRoomsWithoutPrice = 1 },
            "rules" => s with { RulesConfirmed = false },
            "payment" => s with { OfflinePaymentMethods = [] },
            "languages" => s with { LanguagesMissingTypeNames = ["English"] },
            _ => s with { HasCompanyTitle = false }
        };
        var result = PublishReadiness.Evaluate(s);
        Assert.False(result.CanPublish);
        Assert.Equal(key, Assert.Single(result.MissingRequired).Key);
        Assert.True(PublishReadiness.Evaluate(ReadySnapshot() with { OfflinePaymentMethods = [], OnlinePaymentReady = true }).CanPublish);
    }

    [Fact]
    public void PremiumItemsExplainPackageInsteadOfLinkingWhenNotGranted()
    {
        var standard = PublishReadiness.Evaluate(ReadySnapshot());
        var channex = Assert.Single(standard.Later, i => i.Key == "premium-channex");
        Assert.Null(channex.Link);
        Assert.Contains("Premium pakette", channex.Detail);
        var premium = PublishReadiness.Evaluate(ReadySnapshot() with { IsPremium = true, ChannexGranted = true });
        Assert.Equal("/admin/ChannelManager", Assert.Single(premium.Later, i => i.Key == "premium-channex").Link);
        Assert.Contains("seçili değil", Assert.Single(premium.Later, i => i.Key == "premium-ocr").Detail);
    }

    // ---------------------------------------------------------------- W-02: kişi sayısı tekil/çoğul

    private sealed class FakeTranslator(Dictionary<string, string> values) : ITranslator
    {
        public string this[string key] => values.TryGetValue(key, out var v) ? v : $"[{key}]";
        public string Lang => "en";
        public bool IsRtl => false;
        public string NativeName => "English";
        public string FlagIcon => "";
        public string Url(string path) => path;
    }

    [Theory]
    [InlineData(1, "1 person", "1 kişi", "1 شخص")]
    [InlineData(2, "2 people", "2 kişi", "2 أشخاص")]
    [InlineData(5, "5 people", "5 kişi", "5 أشخاص")]
    public void PersonLabelUsesSingularOnlyForOne(int count, string en, string tr, string ar)
    {
        Assert.Equal(en, GuestCountLabel.Persons(new FakeTranslator(new() { ["rooms.person"] = "person", ["rooms.persons"] = "people" }), count));
        Assert.Equal(tr, GuestCountLabel.Persons(new FakeTranslator(new() { ["rooms.person"] = "kişi", ["rooms.persons"] = "kişi" }), count));
        Assert.Equal(ar, GuestCountLabel.Persons(new FakeTranslator(new() { ["rooms.person"] = "شخص", ["rooms.persons"] = "أشخاص" }), count));
    }

    [Fact]
    public void PersonLabelFallsBackToSingularWhenPluralIsNotTranslatedYet() =>
        Assert.Equal("3 person", GuestCountLabel.Persons(new FakeTranslator(new() { ["rooms.person"] = "person" }), 3));

    [Fact]
    public void GuestViewsNoLongerPrintTheSingularKeyAfterACount()
    {
        var root = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web", "Views");
        Assert.True(Directory.Exists(root), root);
        var offenders = Directory.EnumerateFiles(root, "*.cshtml", SearchOption.AllDirectories)
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), "@[\\w.]+ @T\\[\"rooms\\.person\"\\]"))
            .ToList();
        Assert.Empty(offenders);
    }

    // ---------------------------------------------------------------- W-03: rezervasyon bilgilendirme notları

    [Fact]
    public void LegacyDefaultNotesAreTreatedAsUnsetButHotelNotesAreKept()
    {
        foreach (var legacy in ReservationInfoNotes.LegacyDefaults.Values)
        {
            Assert.True(ReservationInfoNotes.IsLegacyDefault(legacy.Replace("\n", "\r\n") + "\r\n"));
            Assert.Null(ReservationInfoNotes.Effective(legacy));
        }
        Assert.Equal("Giriş saati: 14:00", ReservationInfoNotes.Effective(" Giriş saati: 14:00 "));
        Assert.Null(ReservationInfoNotes.Effective("   "));

        var settings = new Dictionary<string, string?>
        {
            ["reservation_info_tr"] = "Otopark ücretsizdir.\r\n\r\nHavuz 09:00-19:00 açıktır.",
            ["reservation_info_en"] = ReservationInfoNotes.LegacyDefaults["en"]
        };
        Assert.Equal(["Otopark ücretsizdir.", "Havuz 09:00-19:00 açıktır."], ReservationInfoNotes.Lines(settings, "tr"));
        // The saved legacy English text is not shown; a language with no entry falls back to Turkish as before.
        Assert.Empty(ReservationInfoNotes.Lines(settings, "en"));
        Assert.Equal(2, ReservationInfoNotes.Lines(settings, "ar").Count);
        Assert.Empty(ReservationInfoNotes.Lines(new Dictionary<string, string?> { ["reservation_info_tr"] = ReservationInfoNotes.LegacyDefaults["tr"] }, "tr"));
    }

    [Fact]
    public void AdminFormNoLongerPrefillsHardCodedTimesOrFortyEightHours()
    {
        var view = File.ReadAllText(Path.Combine(IsolatedSaasHost.FindRepository(),
            "IVA.HotelManagement.Web", "Views", "Admin", "SiteSettings", "Index.cshtml"));
        Assert.DoesNotContain("48 saat", view);
        Assert.DoesNotContain("Giriş saati: 14:00", view);
        Assert.DoesNotContain("48 hours", view);
    }

    [Fact]
    public void GuestEmailInfoLineComesFromConfiguredTimesAndReservationPolicy()
    {
        var settings = new Dictionary<string, string?> { [StayPolicy.CheckInTimeKey] = "15:00", [StayPolicy.CheckOutTimeKey] = "11:00" };
        var until = DateTime.Today.AddDays(20);
        var reservation = new Reservation { FreeCancellationUntil = until };
        var tr = ReservationNotificationService.StayInfoLine(new(), settings, reservation);
        Assert.Equal($"Giriş saati 15:00, çıkış saati 11:00. Ücretsiz iptal: {until:dd.MM.yyyy} tarihine kadar.", tr);
        Assert.DoesNotContain("48", tr);
        Assert.DoesNotContain("14:00", tr);

        var en = ReservationNotificationService.StayInfoLine(new()
        {
            ["email.stay_times"] = "Check-in from {0}, check-out by {1}.", ["email.free_cancellation_until"] = "Free cancellation until {0}."
        }, settings, new Reservation());
        Assert.Equal("Check-in from 15:00, check-out by 11:00.", en);

        // A past deadline (or a broken translation) never produces a wrong promise or an exception.
        var past = ReservationNotificationService.StayInfoLine(new() { ["email.stay_times"] = "{5}" }, settings,
            new Reservation { FreeCancellationUntil = DateTime.Today.AddDays(-1) });
        Assert.Equal("Giriş saati 15:00, çıkış saati 11:00.", past);
    }
}
