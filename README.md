# IVA-SaaS — Çok Kiracılı Otel Yönetim Platformu (PMS)

[![CI](https://github.com/vscr/IVA-SaaS/actions/workflows/ci.yml/badge.svg)](https://github.com/vscr/IVA-SaaS/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-16-336791)

Butik oteller ve villalar için rezervasyon, kanal yönetimi, ödeme ve operasyon süreçlerini yöneten
**white-label B2B SaaS** platformu. Tek otelli bir üretim uygulamasından başlayıp çok kiracılı
(multi-tenant) bir SaaS mimarisine dönüştürüldü.

> Bu repo projenin **vitrin (showcase)** sürümüdür. Müşteriye özel veriler, veri taşıma araçları,
> operasyon script'leri ve iç dokümanlar çıkarılmış; müşteri adları kurgusal adlarla değiştirilmiştir.
> Geliştirme ayrı, özel bir repoda devam etmektedir.

## Öne çıkanlar

- **.NET 10 / ASP.NET Core MVC** — uygulama .NET 8'den .NET 10'a yükseltildi.
- **PostgreSQL** — veritabanı MS SQL Server'dan PostgreSQL'e taşındı (EF Core + Npgsql).
- **Multi-tenant mimari**
  - Tenant kataloğu, doğrulanmış domain üzerinden kiracı çözümleme
  - Rol bazlı üyelik: Owner / Admin / Staff / Acente
  - Kiracı bazında veri, cache ve dosya izolasyonu; scoped ve değiştirilemez `TenantContext`
  - Platform paneli: otel açma, paket/lisans, abonelik ve tahsilat yönetimi
- **Kanal yönetimi (Channex)** — OTA envanter/fiyat/kısıt (ARI) senkronizasyonu, webhook doğrulama,
  iş kaydıyla aynı transaction'da kuyruğa alınan bildirimler ve worker tabanlı gönderim.
- **Ödeme** — Iyzico ve NestPay (3D) sanal POS entegrasyonları, callback doğrulama, iade akışı.
- **Bildirimler** — MailKit ile e-posta, outbox pattern, WhatsApp onay mesajları, check-in hatırlatmaları.
- **Diğer entegrasyonlar** — Google Vision ile pasaport OCR, iCal senkronizasyonu, Google Sheets,
  döviz kuru servisi, KBS (SOAP).
- **Raporlama ve belgeler** — QuestPDF ile rezervasyon PDF'leri, ClosedXML ile Excel çıktıları.
- **Misafir sitesi** — çok dilli (RTL dahil) tema sistemi, oda listesi/detayı, rezervasyon sihirbazı,
  CMS sayfaları, SEO ve PWA desteği.
- **Kurulum sihirbazı** — ilk yönetici, işletme bilgileri, marka, ilk oda ve modül seçimi.

## Mimari

Clean Architecture, dört katman:

```text
IVA.HotelManagement.slnx
├── IVA.HotelManagement.Core            # Entity'ler, DTO'lar, arayüzler, yardımcılar
├── IVA.HotelManagement.Application     # İş servisleri (rezervasyon, fiyat, rapor, bildirim…)
├── IVA.HotelManagement.Infrastructure  # EF Core, tenancy, entegrasyonlar (Channex, ödeme, e-posta, OCR)
├── IVA.HotelManagement.Web             # ASP.NET Core MVC: misafir sitesi, otel paneli, platform paneli
└── IVA.HotelManagement.Tests           # xUnit birim ve HTTP entegrasyon testleri
```

## Teknolojiler

.NET 10 · ASP.NET Core MVC · Entity Framework Core · PostgreSQL · ASP.NET Identity · Serilog ·
xUnit · JavaScript / jQuery · Bootstrap · QuestPDF · ClosedXML · MailKit

## Testler

2.800'den fazla test; bunların bir kısmı gerçek PostgreSQL üzerinde çalışan HTTP entegrasyon testleridir.

```bash
dotnet test IVA.HotelManagement.slnx
```

PostgreSQL gerektiren testler varsayılan olarak atlanır; yerel bir PostgreSQL ile çalıştırmak için
`IVA_RUN_SQL_TESTS=1` ortam değişkenini tanımlayın.

## Yerelde çalıştırma

1. PostgreSQL bağlantı dizesini `IVA.HotelManagement.Web/appsettings.json` içinde veya
   User Secrets / ortam değişkeni ile tanımlayın.
2. Veritabanını oluşturun:

   ```bash
   dotnet ef database update --project IVA.HotelManagement.Infrastructure --startup-project IVA.HotelManagement.Web
   ```

3. Uygulamayı çalıştırın; kurulum tamamlanmadıysa `/Setup` sihirbazına yönlendirilirsiniz.

Ödeme, e-posta, kanal ve OCR anahtarları repoda yer almaz; yer tutucu değerlerle gelir.

## Geliştirici

**Volkan Seçer** — Full-Stack .NET Developer
