using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Models;

namespace IVA.HotelManagement.Web.Infrastructure;

// Günlük KBS ekranı (14.11.2026): resepsiyonun bugünkü kimlik bildirimi işleri. Ekrandaki her sayı, kart durumu ve "sıradaki
// işlem" buradan gelir; görünüm (Views/Admin/Reservations/KbsDaily.cshtml) yalnız çizer, KbsSend aynı kurallarla gönderir.
// Veri yeni alan istemez: giriş/çıkış anı, son hata kodu/mesajı konaklayan kaydında, son deneme sonucu KBS günlüğündedir.

public enum KbsCardBucket { Stay, Arrival, Departure }

/// <summary>Kartta öne çıkan tek işlem.</summary>
public enum KbsPrimaryAction { None, AddGuest, CheckIn, Entry, Exit }

/// <summary>Konaklayanın giriş ya da çıkış bildirimi durumu (ikisi ayrı gösterilir).</summary>
public enum KbsStep { NotDue, Waiting, Off, Sending, Sent, Failed }

/// <summary>Sayaç: kişi ve rezervasyon ayrı.</summary>
public sealed record KbsCount(int People, int Reservations)
{
    public bool Any => People > 0 || Reservations > 0;
}

public sealed class KbsGuestView
{
    public required ReservationGuestDto Guest { get; init; }
    public KbsStep Entry { get; init; }
    public KbsStep Exit { get; init; }

    public int Id => Guest.Id;
    public bool Failed => Entry == KbsStep.Failed || Exit == KbsStep.Failed;
    public KbsOperation? FailedOperation => Exit == KbsStep.Failed ? KbsOperation.Exit : Entry == KbsStep.Failed ? KbsOperation.Entry : null;
    /// <summary>Giriş hiç bildirilmemiş (başarısız deneme dahil); bildirim sürüyorsa değil.</summary>
    public bool CanSendEntry => Guest.KbsEntryAt == null && Entry != KbsStep.Sending;
    /// <summary>Giriş bildirilmiş, çıkış bildirilmemiş; bildirim sürüyorsa değil.</summary>
    public bool CanSendExit => Guest.KbsEntryAt != null && Guest.KbsExitAt == null && Exit != KbsStep.Sending;
    public bool NeedsEntry => Entry is KbsStep.Waiting or KbsStep.Off;
    public bool NeedsExit => Exit is KbsStep.Waiting or KbsStep.Off;

    public string DisplayName => string.IsNullOrWhiteSpace(Guest.FirstName + Guest.LastName)
        ? (Guest.DocumentType == GuestDocumentType.TurkishIdentity ? "T.C. kimlikli konaklayan" : "Konaklayan")
        : (Guest.FirstName + " " + Guest.LastName).Trim();

    public string EntryText => Entry switch
    {
        KbsStep.Sending => "Giriş gönderiliyor",
        KbsStep.Sent => "Giriş bildirildi",
        KbsStep.Failed => "Giriş gönderilemedi",
        KbsStep.Waiting => "Giriş bekliyor",
        KbsStep.Off => "Giriş bekliyor (KBS kapalı)",
        _ => "Giriş bildirilmedi"
    };

    public string ExitText(DateTime checkOut) => Exit switch
    {
        KbsStep.Sending => "Çıkış gönderiliyor",
        KbsStep.Sent => "Çıkış bildirildi",
        KbsStep.Failed => "Çıkış gönderilemedi",
        KbsStep.Waiting => "Çıkış bekliyor",
        KbsStep.Off => "Çıkış bekliyor (KBS kapalı)",
        _ => Guest.KbsEntryAt == null ? "Çıkış: önce giriş" : "Çıkış " + checkOut.ToString("dd.MM")
    };

    /// <summary>Hata alan kayıt için izlenecek adım (yalnız başarısızsa).</summary>
    public KbsNextStep? NextStep => FailedOperation is { } op ? KbsNextStep.For(op, Guest.KbsLastErrorCode, Guest.KbsLastMessage) : null;

    public static string StepClass(KbsStep step) => step switch
    {
        KbsStep.Sent => "is-ok",
        KbsStep.Failed => "is-fail",
        KbsStep.Sending => "is-pending",
        KbsStep.Waiting or KbsStep.Off => "is-wait",
        _ => "is-none"
    };
}

public sealed class KbsCardView
{
    public required ReservationListDto Reservation { get; init; }
    public required IReadOnlyList<KbsGuestView> Guests { get; init; }
    public KbsCardBucket Bucket { get; init; }
    public bool CanAdd { get; init; }
    public bool CanCheckIn { get; init; }
    public bool EntryAllowed { get; init; }
    public bool ExitAllowed { get; init; }
    public bool ExitDue { get; init; }
    public bool KbsEnabled { get; init; }

    public int Id => Reservation.Id;
    public string Room => Reservation.RoomCode;
    public int Expected => Reservation.GuestCount;
    public int Registered => Guests.Count;
    public bool CheckedOut => Reservation.StatusRaw == nameof(ReservationStatus.CheckedOut);
    /// <summary>Kimlik bilgisi eksik kişi (çıkışı yapılmış rezervasyonda sayılmaz).</summary>
    public int MissingPeople => CheckedOut ? 0 : Math.Max(0, Expected - Registered);
    public int FailedCount => Guests.Count(g => g.Failed);

    public IReadOnlyList<KbsGuestView> EntryTargets => EntryAllowed ? Guests.Where(g => g.CanSendEntry).ToList() : [];
    public IReadOnlyList<KbsGuestView> ExitTargets => ExitAllowed ? Guests.Where(g => g.CanSendExit).ToList() : [];
    /// <summary>Toplu çıkışa girenler: yalnız çıkış günü gelmiş (ya da çıkışı yapılmış) rezervasyonda.</summary>
    public IReadOnlyList<KbsGuestView> DueExitTargets => ExitDue ? ExitTargets : [];

    public KbsPrimaryAction Primary =>
        MissingPeople > 0 && CanAdd ? KbsPrimaryAction.AddGuest
        : DueExitTargets.Count > 0 ? KbsPrimaryAction.Exit
        : EntryTargets.Count > 0 ? KbsPrimaryAction.Entry
        : CanCheckIn ? KbsPrimaryAction.CheckIn
        : KbsPrimaryAction.None;

    /// <summary>"2 kişiden 1'i eklendi" — kimlik bilgisi girilenler.</summary>
    public string AddedText => KbsText.Added(Expected, Registered);

    /// <summary>Son KBS bildiriminin karttaki sonucu; hiç deneme yoksa null.</summary>
    public string? ResultText
    {
        get
        {
            var tried = Guests.Where(g => g.Guest.LastKbsOperation != null || g.Entry == KbsStep.Sent).ToList();
            if (tried.Count == 0) return null;
            var ok = Guests.Count(g => !g.Failed && (g.Exit == KbsStep.Sent || g.Entry == KbsStep.Sent));
            var failed = FailedCount;
            var parts = new List<string>();
            if (ok > 0) parts.Add($"{ok}{KbsText.Possessive(ok)} bildirildi");
            if (failed > 0) parts.Add($"{failed}{KbsText.Possessive(failed)} gönderilemedi");
            return parts.Count == 0 ? null : $"KBS: {Registered} kişiden {string.Join(", ", parts)}.";
        }
    }

    public bool AllDone => Registered > 0 && MissingPeople == 0 && Guests.All(g => !g.Failed && !g.NeedsEntry && !g.NeedsExit
        && g.Entry != KbsStep.Sending && g.Exit != KbsStep.Sending);

    /// <summary>Filtre etiketleri: missing, entry, exit, failed.</summary>
    public IReadOnlyList<string> Flags
    {
        get
        {
            var flags = new List<string>();
            if (MissingPeople > 0) flags.Add(KbsDailyBoard.FilterMissing);
            if (Guests.Any(g => g.NeedsEntry)) flags.Add(KbsDailyBoard.FilterEntry);
            if (Guests.Any(g => g.NeedsExit)) flags.Add(KbsDailyBoard.FilterExit);
            if (FailedCount > 0) flags.Add(KbsDailyBoard.FilterFailed);
            return flags;
        }
    }

    /// <summary>Kartın altındaki kısa yol gösterici (işlem düğmesinin ne yaptığı ya da neden düğme olmadığı).</summary>
    public string? Hint(bool canEdit, bool autoNotify)
    {
        if (!canEdit) return MissingPeople > 0 ? $"Kimlik bilgisi eksik: {MissingPeople} kişi." : null;
        if (Primary == KbsPrimaryAction.CheckIn)
            return KbsEnabled && autoNotify
                ? "Misafir gelince girişini yapın; KBS girişi otomatik bildirilir."
                : KbsEnabled ? "Misafir gelince girişini yapın; ardından KBS girişini bildirin."
                : "Misafir gelince girişini yapın.";
        if (Primary != KbsPrimaryAction.None) return null;
        if (AllDone) return "Bu odanın kimlik bildirimleri tamam.";
        if (!KbsEnabled && Guests.Any(g => g.NeedsEntry || g.NeedsExit))
            return "Kayıtlar hazır; KBS bağlantısı açılınca bildirilir.";
        if (Registered > 0 && Guests.Any(g => g.NeedsEntry) && Reservation.StatusRaw != nameof(ReservationStatus.CheckedIn))
            return Reservation.StatusRaw == nameof(ReservationStatus.Pending)
                ? "Rezervasyon onay bekliyor; KBS girişi için önce onaylayıp girişini yapın."
                : "KBS girişi, rezervasyonun girişi yapılınca bildirilir.";
        return null;
    }
}

public sealed class KbsDailyBoard
{
    public const string FilterMissing = "missing";
    public const string FilterEntry = "entry";
    public const string FilterExit = "exit";
    public const string FilterFailed = "failed";
    /// <summary>Tek istekte gönderilebilecek en çok konaklayan (toplu bildirim).</summary>
    public const int MaxSend = 60;

    public required DateTime Today { get; init; }
    public required bool KbsEnabled { get; init; }
    public required IReadOnlyList<KbsCardView> Cards { get; init; }

    public IEnumerable<KbsCardView> Stay => Cards.Where(c => c.Bucket == KbsCardBucket.Stay);
    public IEnumerable<KbsCardView> Arrivals => Cards.Where(c => c.Bucket == KbsCardBucket.Arrival);
    public IEnumerable<KbsCardView> Departures => Cards.Where(c => c.Bucket == KbsCardBucket.Departure);

    public KbsCount Missing => new(Cards.Sum(c => c.MissingPeople), Cards.Count(c => c.MissingPeople > 0));
    public KbsCount EntryPending => Count(g => g.NeedsEntry);
    public KbsCount ExitPending => Count(g => g.NeedsExit);
    public KbsCount Failed => Count(g => g.Failed);
    public bool NothingPending => !Missing.Any && !EntryPending.Any && !ExitPending.Any && !Failed.Any;

    /// <summary>Toplu giriş: girişi yapılmış rezervasyonlarda girişi bildirilmemiş herkes (başarısız olanlar dahil).</summary>
    public IReadOnlyList<KbsCardView> EntryBatch => Cards.Where(c => c.EntryTargets.Count > 0).ToList();
    /// <summary>Toplu çıkış: çıkış günü gelmiş rezervasyonlarda girişi bildirilmiş, çıkışı bildirilmemiş herkes.</summary>
    public IReadOnlyList<KbsCardView> ExitBatch => Cards.Where(c => c.DueExitTargets.Count > 0).ToList();

    public KbsCardView? Find(int reservationId) => Cards.FirstOrDefault(c => c.Id == reservationId);

    private KbsCount Count(Func<KbsGuestView, bool> predicate) =>
        new(Cards.Sum(c => c.Guests.Count(predicate)), Cards.Count(c => c.Guests.Any(predicate)));

    public static string? NormalizeFilter(string? filter) => filter?.Trim().ToLowerInvariant() switch
    {
        FilterMissing => FilterMissing,
        FilterEntry => FilterEntry,
        FilterExit => FilterExit,
        FilterFailed => FilterFailed,
        _ => null
    };

    public static bool Matches(KbsCardView card, string? filter) => filter == null || card.Flags.Contains(filter);

    /// <summary>
    /// Gönderilecekler: ekranda istenen konaklayanlardan yalnız şu an kurala uyanlar (giriş: rezervasyon "Giriş Yapıldı" ve giriş
    /// bildirilmemiş; çıkış: giriş bildirilmiş, çıkış bildirilmemiş). Eski sayfadan gelen ya da artık uygun olmayan atlanır.
    /// </summary>
    public IReadOnlyList<(KbsCardView Card, KbsGuestView Guest)> Targets(KbsOperation op, IEnumerable<int> guestIds)
    {
        var wanted = guestIds.ToHashSet();
        return Cards.SelectMany(c => (op == KbsOperation.Exit ? c.ExitTargets : c.EntryTargets).Select(g => (Card: c, Guest: g)))
            .Where(t => wanted.Contains(t.Guest.Id))
            .Take(MaxSend)
            .ToList();
    }

    public static KbsDailyBoard Build(IReadOnlyList<ReservationListDto> items,
        IReadOnlyDictionary<int, IReadOnlyList<ReservationGuestDto>> guests, DateTime today, bool kbsEnabled, bool canEdit,
        int extraGuestAllowance = 3)
    {
        var day = today.Date;
        var cards = new List<KbsCardView>();
        foreach (var r in items)
        {
            // Üç kova birbirini dışlar: giriş günü bugün → Giriş; çıkış günü bugün → Çıkış; arada → Konaklayan.
            KbsCardBucket? bucket = r.CheckInDate.Date == day ? KbsCardBucket.Arrival
                : r.CheckOutDate.Date == day ? KbsCardBucket.Departure
                : r.CheckInDate.Date < day && r.CheckOutDate.Date > day ? KbsCardBucket.Stay
                : null;
            if (bucket == null) continue;

            var status = r.StatusRaw;
            var checkedIn = status == nameof(ReservationStatus.CheckedIn);
            var checkedOut = status == nameof(ReservationStatus.CheckedOut);
            var exitDue = r.CheckOutDate.Date <= day || checkedOut;
            var list = guests.TryGetValue(r.Id, out var g) ? g : [];
            var views = list.Select(x => new KbsGuestView
            {
                Guest = x,
                Entry = EntryStep(x, kbsEnabled, checkedOut),
                Exit = ExitStep(x, kbsEnabled, exitDue)
            }).ToList();

            cards.Add(new KbsCardView
            {
                Reservation = r,
                Guests = views,
                Bucket = bucket.Value,
                KbsEnabled = kbsEnabled,
                ExitDue = exitDue,
                CanAdd = canEdit && !checkedOut && status is not (nameof(ReservationStatus.Cancelled) or nameof(ReservationStatus.NoShow))
                    && list.Count < r.GuestCount + extraGuestAllowance,
                CanCheckIn = canEdit && status == nameof(ReservationStatus.Confirmed) && r.CheckInDate.Date <= day,
                EntryAllowed = canEdit && kbsEnabled && checkedIn,
                ExitAllowed = canEdit && kbsEnabled && (checkedIn || checkedOut)
            });
        }
        return new KbsDailyBoard { Today = day, KbsEnabled = kbsEnabled, Cards = cards };
    }

    private static KbsStep EntryStep(ReservationGuestDto g, bool kbsEnabled, bool checkedOut)
    {
        if (g.KbsStatus == KbsNotificationStatus.EntryPending) return KbsStep.Sending;
        if (g.LastKbsOperation == nameof(KbsOperation.Entry) && g.LastKbsSuccess == false
            && !(g.KbsEntryAt != null && g.KbsExitAt == null)) return KbsStep.Failed;
        if (g.KbsEntryAt != null) return KbsStep.Sent;
        if (checkedOut) return KbsStep.NotDue;
        return kbsEnabled ? KbsStep.Waiting : KbsStep.Off;
    }

    private static KbsStep ExitStep(ReservationGuestDto g, bool kbsEnabled, bool exitDue)
    {
        if (g.KbsStatus == KbsNotificationStatus.ExitPending) return KbsStep.Sending;
        if (g.LastKbsOperation == nameof(KbsOperation.Exit) && g.LastKbsSuccess == false && g.KbsExitAt == null) return KbsStep.Failed;
        if (g.KbsExitAt != null) return KbsStep.Sent;
        if (g.KbsEntryAt == null || !exitDue) return KbsStep.NotDue;
        return kbsEnabled ? KbsStep.Waiting : KbsStep.Off;
    }
}

/// <summary>Hata alan kayıt için ne yapılacağı. NeedsSettings: KBS ayarlarına gitmek gerekir.</summary>
public sealed record KbsNextStep(string Text, bool NeedsSettings)
{
    public static KbsNextStep For(KbsOperation op, int? code, string? message)
    {
        var m = (message ?? "").ToLowerInvariant();
        if (code == 108 || m.Contains("yapılandırılmamış") || m.Contains("etkinleştirilmemiş") || m.Contains("bilgileri okunamadı"))
            return new("KBS bağlantı ayarları (tesis kodu, yetkili T.C., web servis şifresi) eksik ya da hatalı. Ayarları düzeltip tekrar gönderin.", true);
        if (code == 107)
            return op == KbsOperation.Exit
                ? new("KBS çıkış bilgisini kabul etmedi. Tekrar deneyin; sürerse kaydı KBS ekranından kontrol edin.", false)
                : new("KBS bilgileri kabul etmedi. Belge no, ad soyad, uyruk ve doğum tarihini kontrol edin; yanlışsa konaklayanı silip doğru bilgilerle yeniden ekleyin, sonra tekrar gönderin.", false);
        if (code == 101)
            return new("KBS'de bu kişinin giriş kaydı bulunamadı. Girişin KBS'de görünüp görünmediğini kontrol edin.", false);
        if (m.Contains("başka bir kbs işlemi"))
            return new("Bu kişi için başka bir bildirim sürüyor. İki dakika sonra sayfayı yenileyip tekrar deneyin.", false);
        if (code is >= 102 and <= 106 || code == null)
            return new("KBS servisine ulaşılamadı ya da servis geçici hata verdi. Birkaç dakika sonra \"Tekrar dene\" ile yeniden gönderin; sürerse internet bağlantısını ve KBS ayarlarını kontrol edin.", false);
        return new("Bilgileri kontrol edip \"Tekrar dene\" ile yeniden gönderin.", false);
    }
}

/// <summary>Ekrandaki ve bildirimdeki Türkçe sayı metinleri.</summary>
public static class KbsText
{
    /// <summary>Sayıdan sonra iyelik eki: 1'i, 2'si, 3'ü, 6'sı, 9'u, 10'u, 40'ı, 100'ü …</summary>
    public static string Possessive(int n)
    {
        n = Math.Abs(n);
        if (n == 0) return "'ı";
        var last = n % 10;
        if (last != 0)
            return last switch { 1 or 5 or 8 => "'i", 2 or 7 => "'si", 3 or 4 => "'ü", 6 => "'sı", _ => "'u" };
        var tens = n / 10 % 10;
        if (tens != 0)
            return tens switch { 1 or 3 => "'u", 2 or 5 => "'si", 4 or 6 or 9 => "'ı", _ => "'i" };
        if (n / 100 % 10 != 0) return "'ü";
        return n % 1_000_000 == 0 ? "'u" : "'i";
    }

    /// <summary>"2 kişiden 1'i eklendi"; rezervasyondakinden fazla kişi eklendiyse "3 kişi eklendi (rezervasyonda 2 kişi)".</summary>
    public static string Added(int expected, int registered) =>
        registered > expected
            ? $"{registered} kişi eklendi (rezervasyonda {expected} kişi)"
            : $"{expected} kişiden {registered}{Possessive(registered)} eklendi";

    public static string OperationName(KbsOperation op) => op == KbsOperation.Exit ? "KBS çıkışı" : "KBS girişi";

    /// <summary>Konaklayan eklendikten sonraki bildirim: "Oda 102: 2 kişiden 1'i eklendi."</summary>
    public static string GuestAdded(string room, int expected, int registered) =>
        $"Oda {room}: {Added(expected, registered)}" + (registered == expected ? "; kimlik bilgileri tamam." : ".");

    /// <summary>Toplu/tekil KBS gönderiminin sonucu. Kişisel veri (belge no) içermez; oda kodu ve sayılar yazılır.</summary>
    public static (string Key, string Text) SendSummary(KbsOperation op, IReadOnlyList<(string Room, KbsServiceResult Result)> outcomes,
        int skippedBefore)
    {
        var name = OperationName(op);
        if (outcomes.Count == 0)
            return ("WarningMessage", "Gönderilecek kişi kalmadı; liste güncellendi.");
        var sent = outcomes.Where(o => o.Result.Success).ToList();
        var skipped = skippedBefore + outcomes.Count(o => !o.Result.Success && o.Result.ErrorCode == IVA.HotelManagement.Application.Services.KbsIntegrationService.SkipCode);
        var failed = outcomes.Where(o => !o.Result.Success && o.Result.ErrorCode != IVA.HotelManagement.Application.Services.KbsIntegrationService.SkipCode).ToList();
        var rooms = outcomes.Select(o => o.Room).Distinct().ToList();
        var prefix = rooms.Count == 1 ? $"Oda {rooms[0]}: " : "";
        var skipNote = skipped > 0 ? $" {skipped} kişi zaten bildirilmişti, tekrar gönderilmedi." : "";
        var failedRooms = string.Join(", ", failed.Select(f => f.Room).Distinct().Select(r => "Oda " + r));

        if (failed.Count == 0)
        {
            if (sent.Count == 0) return ("WarningMessage", "Gönderilecek kişi kalmadı; liste güncellendi." + skipNote);
            var text = rooms.Count > 1 ? $"{name}: {rooms.Count} odada {sent.Count} kişi bildirildi."
                : sent.Count == 1 ? $"{prefix}{name} bildirildi."
                : $"{prefix}{sent.Count} kişinin {name} bildirildi.";
            return ("SuccessMessage", text + skipNote);
        }
        if (sent.Count == 0)
        {
            var reason = failed.Count == 1 || failed.Select(f => f.Result.Message).Distinct().Count() == 1 ? " " + failed[0].Result.Message.TrimEnd('.') + "." : "";
            var who = failed.Count == 1 ? "" : $" ({failed.Count} kişi{(rooms.Count > 1 ? ", " + failedRooms : "")})";
            return ("ErrorMessage", $"{prefix}{name} gönderilemedi{who}.{reason} Ne yapılacağı kartta yazıyor.");
        }
        return ("WarningMessage",
            $"{name}: {sent.Count} kişi bildirildi, {failed.Count} kişi gönderilemedi ({failedRooms}). Ne yapılacağı kartta yazıyor." + skipNote);
    }
}
