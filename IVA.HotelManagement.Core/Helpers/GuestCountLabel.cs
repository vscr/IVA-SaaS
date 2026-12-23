using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Kişi sayısı etiketi (W-02): 1 için tekil (<c>rooms.person</c>), 1'den fazlası için çoğul (<c>rooms.persons</c>) çeviri anahtarı.
/// Türkçede sayıdan sonra ad tekil kalır ("5 kişi"); İngilizcede "1 person / 5 people"; Arapçada "1 شخص / 5 أشخاص".
/// Çoğul anahtar henüz çevrilmemişse tekil anahtara düşer (eski veritabanında köşeli parantezli anahtar görünmez).
/// </summary>
public static class GuestCountLabel
{
    public const string SingularKey = "rooms.person";
    public const string PluralKey = "rooms.persons";

    public static string Persons(ITranslator translator, int count) => $"{count} {PersonsWord(translator, count)}";

    public static string PersonsWord(ITranslator translator, int count)
    {
        if (count == 1) return translator[SingularKey];
        var plural = translator[PluralKey];
        return string.IsNullOrEmpty(plural) || plural == $"[{PluralKey}]" ? translator[SingularKey] : plural;
    }
}
