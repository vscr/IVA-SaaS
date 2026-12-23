using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage rezervasyon sihirbazının saf yardımcıları: koşul sürümü (LegalConsent) ve kimlik numarası (GuestIdentity).
public sealed class ReservationWizardHelperTests
{
    private const string ValidTc = "10000000146";

    [Fact]
    public void Ayni_metinler_ayni_surumu_verir_satir_sonu_farki_onemsiz()
    {
        var a = LegalConsent.Version([("distance", "Madde 1\nMadde 2"), ("privacy", "Gizlilik")]);
        var b = LegalConsent.Version([("distance", "Madde 1\r\nMadde 2  "), ("privacy", "Gizlilik")]);

        Assert.Equal(a, b);
        Assert.StartsWith("v1-", a);
        Assert.True(a.Length <= LegalConsent.VersionMaxLength);
    }

    [Fact]
    public void Metin_ya_da_belge_degisince_surum_degisir()
    {
        var baseline = LegalConsent.Version([("distance", "Madde 1"), ("privacy", "Gizlilik")]);

        Assert.NotEqual(baseline, LegalConsent.Version([("distance", "Madde 1 (güncel)"), ("privacy", "Gizlilik")]));
        Assert.NotEqual(baseline, LegalConsent.Version([("distance", "Madde 1")]));
        Assert.NotEqual(baseline, LegalConsent.Version([("privacy", "Gizlilik"), ("distance", "Madde 1")]));
    }

    [Fact]
    public void Gorunur_belge_yoksa_surum_none()
    {
        Assert.Equal(LegalConsent.NoDocuments, LegalConsent.Version([]));
    }

    [Fact]
    public void Tc_Kontrol_Haneleri_Pasaport_Harf_Rakam_Tur_Cikarimi()
    {
        Assert.Equal(ValidTc, GuestIdentity.NormalizeTc(" 100 0000 0146 "));
        Assert.Null(GuestIdentity.NormalizeTc("10000000147"));   // son hane yanlış
        Assert.Null(GuestIdentity.NormalizeTc("01234567890"));   // 0 ile başlayamaz
        Assert.Equal("U1234567", GuestIdentity.NormalizePassport(" u12-345 67 "));
        Assert.Null(GuestIdentity.NormalizePassport("U12"));
        Assert.Null(GuestIdentity.NormalizePassport("U1234/567"));
        Assert.Equal(GuestIdentity.TurkishIdentity, GuestIdentity.Infer(ValidTc));
        Assert.Equal(GuestIdentity.Passport, GuestIdentity.Infer("U12345678"));
        Assert.Equal(GuestIdentity.TurkishIdentity, GuestIdentity.ParseType("TurkishIdentity"));
        Assert.Null(GuestIdentity.ParseType("ForeignIdentity"));
    }
}
