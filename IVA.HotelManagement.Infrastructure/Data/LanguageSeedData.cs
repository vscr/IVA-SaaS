using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Data;

public static class LanguageSeedData
{
    // =====================================================================
    // DİLLER + İLK ÇEVİRİLER
    // =====================================================================
    public static async Task SeedLanguagesAndTranslationsAsync(ApplicationDbContext context)
    {
        if (!await context.Languages.AnyAsync())
        {
            context.Languages.AddRange(new List<Language>
            {
                new() { Code="tr", Name="Türkçe",   NativeName="Türkçe",    FlagIcon="🇹🇷", IsRtl=false, IsDefault=true,  IsActive=true, DisplayOrder=1 },
                new() { Code="en", Name="İngilizce", NativeName="English",   FlagIcon="🇬🇧", IsRtl=false, IsDefault=false, IsActive=true, DisplayOrder=2 },
                new() { Code="ar", Name="Arapça",    NativeName="العربية",   FlagIcon="🇸🇦", IsRtl=true,  IsDefault=false, IsActive=true, DisplayOrder=3 }
            });
            await context.SaveChangesAsync();
        }

        if (!await context.Translations.AnyAsync())
        {
            var tr = await context.Languages.FirstAsync(l => l.Code == "tr");
            var en = await context.Languages.FirstAsync(l => l.Code == "en");
            var ar = await context.Languages.FirstAsync(l => l.Code == "ar");

            var list = new List<Translation>();

            void T(int langId, string key, string value, string section)
                => list.Add(new Translation { LanguageId = langId, Key = key, Value = value, Section = section, UpdatedAt = DateTime.UtcNow });

            // NAVIGATION
            T(tr.Id, "nav.home", "Ana Sayfa", "navigation"); T(en.Id, "nav.home", "Home", "navigation"); T(ar.Id, "nav.home", "الرئيسية", "navigation");
            T(tr.Id, "nav.rooms", "Odalarımız", "navigation"); T(en.Id, "nav.rooms", "Our Rooms", "navigation"); T(ar.Id, "nav.rooms", "غرفنا", "navigation");
            T(tr.Id, "nav.about", "Hakkımızda", "navigation"); T(en.Id, "nav.about", "About", "navigation"); T(ar.Id, "nav.about", "من نحن", "navigation");
            T(tr.Id, "nav.contact", "İletişim", "navigation"); T(en.Id, "nav.contact", "Contact", "navigation"); T(ar.Id, "nav.contact", "اتصل بنا", "navigation");
            T(tr.Id, "nav.book_now", "Rezervasyon Yap", "navigation"); T(en.Id, "nav.book_now", "Book Now", "navigation"); T(ar.Id, "nav.book_now", "احجز الآن", "navigation");
            T(tr.Id, "nav.language", "Dil", "navigation"); T(en.Id, "nav.language", "Language", "navigation"); T(ar.Id, "nav.language", "اللغة", "navigation");

            // HOME
            T(tr.Id, "home.hero.badge", "BUTİK KONAKLAMA DENEYİMİ", "home"); T(en.Id, "home.hero.badge", "BOUTIQUE STAY EXPERIENCE", "home"); T(ar.Id, "home.hero.badge", "تجربة إقامة بوتيك", "home");
            T(tr.Id, "home.hero.title", "Hotel Management", "home"); T(en.Id, "home.hero.title", "Hotel Management", "home"); T(ar.Id, "home.hero.title", "الفندق", "home");
            T(tr.Id, "home.hero.subtitle", "Doğayla iç içe, huzurlu bir konaklama deneyimi", "home"); T(en.Id, "home.hero.subtitle", "A peaceful accommodation experience surrounded by nature", "home"); T(ar.Id, "home.hero.subtitle", "تجربة إقامة هادئة وسط الطبيعة", "home");
            T(tr.Id, "home.hero.cta", "Odalarımızı Keşfedin", "home"); T(en.Id, "home.hero.cta", "Explore Our Rooms", "home"); T(ar.Id, "home.hero.cta", "اكتشف غرفنا", "home");
            T(tr.Id, "home.villas.title", "Odalarımız", "home"); T(en.Id, "home.villas.title", "Our Rooms", "home"); T(ar.Id, "home.villas.title", "غرفنا", "home");
            T(tr.Id, "home.villas.subtitle", "Özenle hazırlanan odalarımızda konforlu bir konaklama sizi bekliyor", "home"); T(en.Id, "home.villas.subtitle", "A comfortable stay awaits you in our carefully prepared rooms", "home"); T(ar.Id, "home.villas.subtitle", "إقامة مريحة في غرفنا المجهزة بعناية", "home");
            T(tr.Id, "home.about.title", "Hotel Management Hakkında", "home"); T(en.Id, "home.about.title", "About Hotel Management", "home"); T(ar.Id, "home.about.title", "عن الفندق", "home");
            T(tr.Id, "home.about.text", "Tesisimiz, misafirlerine huzurlu ve konforlu bir konaklama deneyimi sunar.", "home");
            T(en.Id, "home.about.text", "Our property offers guests a peaceful and comfortable accommodation experience.", "home");
            T(ar.Id, "home.about.text", "يقدم الفندق لضيوفه تجربة إقامة هادئة ومريحة.", "home");
            T(tr.Id, "home.features.wifi", "Ücretsiz Wi-Fi", "home"); T(en.Id, "home.features.wifi", "Free Wi-Fi", "home"); T(ar.Id, "home.features.wifi", "واي فاي مجاني", "home");
            T(tr.Id, "home.features.parking", "Ücretsiz Otopark", "home"); T(en.Id, "home.features.parking", "Free Parking", "home"); T(ar.Id, "home.features.parking", "موقف مجاني", "home");
            T(tr.Id, "home.features.breakfast", "Kahvaltı Dahil", "home"); T(en.Id, "home.features.breakfast", "Breakfast Included", "home"); T(ar.Id, "home.features.breakfast", "فطور شامل", "home");
            T(tr.Id, "home.features.nature", "Doğa İçinde", "home"); T(en.Id, "home.features.nature", "In Nature", "home"); T(ar.Id, "home.features.nature", "في الطبيعة", "home");

            // ROOMS
            T(tr.Id, "rooms.title", "Odalarımız", "rooms"); T(en.Id, "rooms.title", "Our Rooms", "rooms"); T(ar.Id, "rooms.title", "غرفنا", "rooms");
            T(tr.Id, "rooms.subtitle", "Size en uygun odayı seçin", "rooms"); T(en.Id, "rooms.subtitle", "Choose the room that suits you best", "rooms"); T(ar.Id, "rooms.subtitle", "اختر الغرفة المناسبة لك", "rooms");
            T(tr.Id, "rooms.capacity", "Kapasite", "rooms"); T(en.Id, "rooms.capacity", "Capacity", "rooms"); T(ar.Id, "rooms.capacity", "السعة", "rooms");
            T(tr.Id, "rooms.person", "kişi", "rooms"); T(en.Id, "rooms.person", "person", "rooms"); T(ar.Id, "rooms.person", "شخص", "rooms");
            T(tr.Id, "rooms.persons", "kişi", "rooms"); T(en.Id, "rooms.persons", "people", "rooms"); T(ar.Id, "rooms.persons", "أشخاص", "rooms");
            T(tr.Id, "rooms.per_night", "/ gece", "rooms"); T(en.Id, "rooms.per_night", "/ night", "rooms"); T(ar.Id, "rooms.per_night", "/ ليلة", "rooms");
            T(tr.Id, "rooms.starting_from", "başlayan fiyatlarla", "rooms"); T(en.Id, "rooms.starting_from", "starting from", "rooms"); T(ar.Id, "rooms.starting_from", "ابتداءً من", "rooms");
            T(tr.Id, "rooms.details", "Detayları Gör", "rooms"); T(en.Id, "rooms.details", "View Details", "rooms"); T(ar.Id, "rooms.details", "عرض التفاصيل", "rooms");
            T(tr.Id, "rooms.book_now", "Hemen Rezervasyon Yap", "rooms"); T(en.Id, "rooms.book_now", "Book Now", "rooms"); T(ar.Id, "rooms.book_now", "احجز الآن", "rooms");
            T(tr.Id, "rooms.photos", "Fotoğraflar", "rooms"); T(en.Id, "rooms.photos", "Photos", "rooms"); T(ar.Id, "rooms.photos", "الصور", "rooms");
            T(tr.Id, "rooms.description", "Oda Açıklaması", "rooms"); T(en.Id, "rooms.description", "Room Description", "rooms"); T(ar.Id, "rooms.description", "وصف الغرفة", "rooms");
            T(tr.Id, "rooms.amenities", "Olanaklar", "rooms"); T(en.Id, "rooms.amenities", "Amenities", "rooms"); T(ar.Id, "rooms.amenities", "المرافق", "rooms");
            T(tr.Id, "rooms.availability", "Müsaitlik", "rooms"); T(en.Id, "rooms.availability", "Availability", "rooms"); T(ar.Id, "rooms.availability", "التوفر", "rooms");

            // RESERVATION
            T(tr.Id, "reservation.title", "Rezervasyon", "reservation"); T(en.Id, "reservation.title", "Reservation", "reservation"); T(ar.Id, "reservation.title", "الحجز", "reservation");
            T(tr.Id, "reservation.checkin", "Giriş Tarihi", "reservation"); T(en.Id, "reservation.checkin", "Check-in Date", "reservation"); T(ar.Id, "reservation.checkin", "تاريخ الوصول", "reservation");
            T(tr.Id, "reservation.checkout", "Çıkış Tarihi", "reservation"); T(en.Id, "reservation.checkout", "Check-out Date", "reservation"); T(ar.Id, "reservation.checkout", "تاريخ المغادرة", "reservation");
            T(tr.Id, "reservation.guest_name", "Ad Soyad", "reservation"); T(en.Id, "reservation.guest_name", "Full Name", "reservation"); T(ar.Id, "reservation.guest_name", "الاسم الكامل", "reservation");
            T(tr.Id, "reservation.guest_phone", "Telefon", "reservation"); T(en.Id, "reservation.guest_phone", "Phone", "reservation"); T(ar.Id, "reservation.guest_phone", "الهاتف", "reservation");
            T(tr.Id, "reservation.guest_count", "Misafir Sayısı", "reservation"); T(en.Id, "reservation.guest_count", "Number of Guests", "reservation"); T(ar.Id, "reservation.guest_count", "عدد الضيوف", "reservation");
            T(tr.Id, "reservation.notes", "Notlar", "reservation"); T(en.Id, "reservation.notes", "Notes", "reservation"); T(ar.Id, "reservation.notes", "ملاحظات", "reservation");
            T(tr.Id, "reservation.notes_placeholder", "Özel isteklerinizi belirtebilirsiniz...", "reservation"); T(en.Id, "reservation.notes_placeholder", "You can specify your special requests...", "reservation"); T(ar.Id, "reservation.notes_placeholder", "يمكنك تحديد طلباتك الخاصة...", "reservation");
            T(tr.Id, "reservation.total_price", "Toplam Tutar", "reservation"); T(en.Id, "reservation.total_price", "Total Price", "reservation"); T(ar.Id, "reservation.total_price", "السعر الإجمالي", "reservation");
            T(tr.Id, "reservation.night_count", "gece", "reservation"); T(en.Id, "reservation.night_count", "night(s)", "reservation"); T(ar.Id, "reservation.night_count", "ليلة", "reservation");
            T(tr.Id, "reservation.price_per_night", "Gecelik Fiyat", "reservation"); T(en.Id, "reservation.price_per_night", "Price Per Night", "reservation"); T(ar.Id, "reservation.price_per_night", "سعر الليلة", "reservation");
            T(tr.Id, "reservation.submit", "Rezervasyon Yap", "reservation"); T(en.Id, "reservation.submit", "Make Reservation", "reservation"); T(ar.Id, "reservation.submit", "إجراء الحجز", "reservation");
            T(tr.Id, "reservation.summary", "Rezervasyon Özeti", "reservation"); T(en.Id, "reservation.summary", "Reservation Summary", "reservation"); T(ar.Id, "reservation.summary", "ملخص الحجز", "reservation");
            T(tr.Id, "reservation.select_dates", "Tarih seçiniz", "reservation"); T(en.Id, "reservation.select_dates", "Select dates", "reservation"); T(ar.Id, "reservation.select_dates", "اختر التواريخ", "reservation");
            T(tr.Id, "reservation.not_available", "Seçilen tarihler müsait değil", "reservation"); T(en.Id, "reservation.not_available", "Selected dates are not available", "reservation"); T(ar.Id, "reservation.not_available", "التواريخ المحددة غير متاحة", "reservation");
            T(tr.Id, "reservation.min_nights", "Minimum 1 gece konaklama gereklidir", "reservation"); T(en.Id, "reservation.min_nights", "Minimum 1 night stay is required", "reservation"); T(ar.Id, "reservation.min_nights", "مطلوب إقامة ليلة واحدة على الأقل", "reservation");

            // CONFIRMATION
            T(tr.Id, "confirmation.title", "Rezervasyon Onayı", "confirmation"); T(en.Id, "confirmation.title", "Reservation Confirmation", "confirmation"); T(ar.Id, "confirmation.title", "تأكيد الحجز", "confirmation");
            T(tr.Id, "confirmation.success", "Rezervasyonunuz başarıyla alındı!", "confirmation"); T(en.Id, "confirmation.success", "Your reservation has been received!", "confirmation"); T(ar.Id, "confirmation.success", "تم استلام حجزك بنجاح!", "confirmation");
            T(tr.Id, "confirmation.message", "En kısa sürede sizinle iletişime geçeceğiz.", "confirmation"); T(en.Id, "confirmation.message", "We will contact you as soon as possible.", "confirmation"); T(ar.Id, "confirmation.message", "سنتواصل معك في أقرب وقت ممكن.", "confirmation");
            T(tr.Id, "confirmation.details", "Rezervasyon Detayları", "confirmation"); T(en.Id, "confirmation.details", "Reservation Details", "confirmation"); T(ar.Id, "confirmation.details", "تفاصيل الحجز", "confirmation");
            T(tr.Id, "confirmation.back_home", "Ana Sayfaya Dön", "confirmation"); T(en.Id, "confirmation.back_home", "Back to Home", "confirmation"); T(ar.Id, "confirmation.back_home", "العودة للرئيسية", "confirmation");

            // FOOTER
            T(tr.Id, "footer.address", "Adres", "footer"); T(en.Id, "footer.address", "Address", "footer"); T(ar.Id, "footer.address", "العنوان", "footer");
            T(tr.Id, "footer.phone", "Telefon", "footer"); T(en.Id, "footer.phone", "Phone", "footer"); T(ar.Id, "footer.phone", "الهاتف", "footer");
            T(tr.Id, "footer.email", "E-posta", "footer"); T(en.Id, "footer.email", "Email", "footer"); T(ar.Id, "footer.email", "البريد الإلكتروني", "footer");
            T(tr.Id, "footer.rights", "Tüm hakları saklıdır.", "footer"); T(en.Id, "footer.rights", "All rights reserved.", "footer"); T(ar.Id, "footer.rights", "جميع الحقوق محفوظة.", "footer");
            T(tr.Id, "footer.quick_links", "Hızlı Linkler", "footer"); T(en.Id, "footer.quick_links", "Quick Links", "footer"); T(ar.Id, "footer.quick_links", "روابط سريعة", "footer");
            T(tr.Id, "footer.contact_info", "İletişim Bilgileri", "footer"); T(en.Id, "footer.contact_info", "Contact Info", "footer"); T(ar.Id, "footer.contact_info", "معلومات الاتصال", "footer");

            // COMMON
            T(tr.Id, "common.loading", "Yükleniyor...", "common"); T(en.Id, "common.loading", "Loading...", "common"); T(ar.Id, "common.loading", "جاري التحميل...", "common");
            T(tr.Id, "common.error", "Bir hata oluştu", "common"); T(en.Id, "common.error", "An error occurred", "common"); T(ar.Id, "common.error", "حدث خطأ", "common");
            T(tr.Id, "common.success", "Başarılı", "common"); T(en.Id, "common.success", "Success", "common"); T(ar.Id, "common.success", "نجاح", "common");
            T(tr.Id, "common.cancel", "İptal", "common"); T(en.Id, "common.cancel", "Cancel", "common"); T(ar.Id, "common.cancel", "إلغاء", "common");
            T(tr.Id, "common.save", "Kaydet", "common"); T(en.Id, "common.save", "Save", "common"); T(ar.Id, "common.save", "حفظ", "common");
            T(tr.Id, "common.close", "Kapat", "common"); T(en.Id, "common.close", "Close", "common"); T(ar.Id, "common.close", "إغلاق", "common");
            T(tr.Id, "common.back", "Geri", "common"); T(en.Id, "common.back", "Back", "common"); T(ar.Id, "common.back", "رجوع", "common");
            T(tr.Id, "common.next", "İleri", "common"); T(en.Id, "common.next", "Next", "common"); T(ar.Id, "common.next", "التالي", "common");
            T(tr.Id, "common.currency_symbol", "₺", "common"); T(en.Id, "common.currency_symbol", "₺", "common"); T(ar.Id, "common.currency_symbol", "₺", "common");
            T(tr.Id, "common.phone_prefix", "+90", "common"); T(en.Id, "common.phone_prefix", "+90", "common"); T(ar.Id, "common.phone_prefix", "+90", "common");

            context.Translations.AddRange(list);
            await context.SaveChangesAsync();
        }
    }

    // =====================================================================
    // EKSİK ÇEVİRİLERİ TAMAMLA (incremental — zaten varsa dokunmaz)
    // =====================================================================
    public static async Task SeedMissingTranslationsAsync(ApplicationDbContext context)
    {
        var trLang = await context.Languages.FirstOrDefaultAsync(l => l.Code == "tr");
        var enLang = await context.Languages.FirstOrDefaultAsync(l => l.Code == "en");
        var arLang = await context.Languages.FirstOrDefaultAsync(l => l.Code == "ar");

        if (trLang == null) return;

        var existingKeys = (await context.Translations
            .Select(t => t.LanguageId + ":" + t.Key)
            .ToListAsync())
            .ToHashSet();

        var newTranslations = new List<Translation>();

        void Add(int langId, string key, string value, string section)
        {
            if (existingKeys.Add(langId + ":" + key))
                newTranslations.Add(new Translation { LanguageId = langId, Key = key, Value = value, Section = section, UpdatedAt = DateTime.UtcNow });
        }

        void Tri(string key, string tr, string en, string ar, string section)
        {
            Add(trLang.Id, key, tr, section);
            if (enLang != null) Add(enLang.Id, key, en, section);
            if (arLang != null) Add(arLang.Id, key, ar, section);
        }

        // ── ÖDEME ────────────────────────────────────────────────────────
        Tri("payment.bank_title", "Banka Havalesi / EFT Bilgileri", "Bank Transfer / EFT Details", "تفاصيل التحويل البنكي", "payment");
        Tri("wizard.no_payment_method", "Bu otel şu an çevrimiçi rezervasyon almıyor. Rezervasyon için otelle iletişime geçin.", "This hotel is not taking online reservations right now. Please contact the hotel to book.", "لا يقبل هذا الفندق الحجوزات عبر الإنترنت حاليًا. يرجى التواصل مع الفندق للحجز.", "payment");
        Tri("payment.bank_name", "Banka", "Bank", "البنك", "payment");
        Tri("payment.account_holder", "Hesap Sahibi", "Account Holder", "صاحب الحساب", "payment");
        Tri("payment.wu_title", "Western Union Bilgileri", "Western Union Details", "تفاصيل ويسترن يونيون", "payment");
        Tri("payment.wu_receiver", "Alıcı", "Receiver", "المستلم", "payment");
        Tri("payment.wu_country", "Ülke", "Country", "الدولة", "payment");
        Tri("payment.wu_note", "Not", "Note", "ملاحظة", "payment");
        Tri("payment.copy", "Kopyala", "Copy", "نسخ", "payment");
        Tri("payment.copied", "Kopyalandı!", "Copied!", "تم النسخ!", "payment");
        Tri("payment.notice", "Ödemenizi yaptıktan sonra rezervasyonunuz aktif hale gelecektir.", "Your reservation will be activated after payment is received.", "سيتم تفعيل حجزكم بعد استلام الدفع.", "payment");
        Tri("payment.notice_detail", "Ödeme dekontunuzu WhatsApp veya e-posta ile paylaşabilirsiniz.", "You can share your payment receipt via WhatsApp or e-mail.", "يمكنكم مشاركة إيصال الدفع عبر واتساب أو البريد الإلكتروني.", "payment");
        Tri("payment.online_method_label", "Online Ödeme (Kredi Kartı)", "Online Payment (Credit Card)", "الدفع عبر الإنترنت (بطاقة ائتمان)", "payment");
        Tri("payment.western_union_label", "Western Union", "Western Union", "ويسترن يونيون", "payment");
        Tri("payment.success_message", "Ödemeniz başarıyla alındı!", "Your payment has been received successfully!", "تم استلام دفعتك بنجاح!", "payment");
        Tri("payment.online_pay_button", "Online Öde", "Pay Online", "الدفع عبر الإنترنت", "payment");
        Tri("payment.redirect_title", "Bankanın güvenli ödeme sayfasına yönlendiriliyorsunuz", "Taking you to the bank’s secure payment page", "جارٍ تحويلك إلى صفحة الدفع الآمنة لدى البنك", "payment");
        Tri("payment.redirect_intro", "Yönlendirme başlamazsa aşağıdaki düğmeye dokunun.", "If you are not redirected, use the button below.", "إذا لم يتم تحويلك، اضغط على الزر أدناه.", "payment");
        Tri("payment.redirect_continue", "Bankanın güvenli ödeme sayfasına geç", "Continue to the bank’s secure payment page", "المتابعة إلى صفحة الدفع الآمنة لدى البنك", "payment");
        Tri("payment.redirect_card_notice", "Kart bilgilerinizi yalnız bankanın sayfasında girersiniz.", "Enter your card details only on the bank’s page.", "أدخل بيانات بطاقتك على صفحة البنك فقط.", "payment");
        Tri("payment.checkout_title", "Ödeme", "Payment", "الدفع", "payment");

        // ── ONAY SAYFASI ─────────────────────────────────────────────────
        Tri("confirmation.cancelled_title", "Rezervasyon Süresi Doldu", "Reservation Expired", "انتهت صلاحية الحجز", "confirmation");
        Tri("confirmation.cancelled_subtitle", "Ödeme süresi içinde tamamlanmadığı için rezervasyon iptal edildi", "This reservation was cancelled because payment was not completed in time", "تم إلغاء هذا الحجز لعدم إتمام الدفع في الوقت المحدد", "confirmation");
        Tri("confirmation.cancelled_note", "Bu rezervasyon, belirlenen ödeme süresi içinde tamamlanmadığı için otomatik olarak iptal edilmiştir. Tarihler hâlâ uygunsa lütfen yeni bir rezervasyon oluşturun.", "This reservation was automatically cancelled because payment was not completed within the allowed time. If the dates are still available, please create a new reservation.", "تم إلغاء هذا الحجز تلقائيًا لعدم إتمام الدفع خلال المدة المحددة. إذا كانت التواريخ متاحة، يرجى إجراء حجز جديد.", "confirmation");
        Tri("confirmation.cancelled_generic_title", "Rezervasyon İptal Edildi", "Reservation Cancelled", "تم إلغاء الحجز", "confirmation");
        Tri("confirmation.cancelled_generic_subtitle", "Bu rezervasyon iptal edildi.", "This reservation has been cancelled.", "تم إلغاء هذا الحجز.", "confirmation");
        Tri("confirmation.cancelled_generic_note", "Ödeme veya iade durumuyla ilgili bilgi için otelle iletişime geçin.", "Contact the hotel for information about any payment or refund.", "تواصل مع الفندق للاستفسار عن أي دفعة أو استرداد.", "confirmation");
        Tri("confirmation.noshow_title", "Gelmedi", "No-show", "لم يحضر", "confirmation");
        Tri("confirmation.noshow_subtitle", "Bu rezervasyon için giriş kaydedilmedi.", "No check-in was recorded for this reservation.", "لم يُسجَّل وصول لهذا الحجز.", "confirmation");
        Tri("confirmation.noshow_note", "Alınan ödeme korunur. İade gerekiyorsa otelle iletişime geçin.", "Payments already collected remain recorded. Contact the hotel about any refund.", "تبقى المدفوعات المسجلة محفوظة. تواصل مع الفندق بشأن أي استرداد.", "confirmation");
        Tri("confirmation.pending_note_banktransfer", "Rezervasyonunuzun kesinleşmesi için {0} saat içinde banka havalesini tamamlamanız gerekmektedir. Bu süre içinde ödeme yapılmazsa rezervasyon otomatik olarak iptal edilir.", "Please complete your bank transfer within {0} hours to confirm your reservation. If payment is not received within this time, the reservation will be automatically cancelled.", "يرجى إتمام التحويل البنكي خلال {0} ساعة لتأكيد حجزك. إذا لم يتم الدفع خلال هذه المدة، سيتم إلغاء الحجز تلقائيًا.", "confirmation");
        Tri("confirmation.pending_note_westernunion", "Rezervasyonunuzun kesinleşmesi için {0} saat içinde Western Union ile ödemeyi tamamlamanız gerekmektedir. Bu süre içinde ödeme yapılmazsa rezervasyon otomatik olarak iptal edilir.", "Please complete your Western Union payment within {0} hours to confirm your reservation. If payment is not received within this time, the reservation will be automatically cancelled.", "يرجى إتمام الدفع عبر ويسترن يونيون خلال {0} ساعة لتأكيد حجزك. إذا لم يتم الدفع خلال هذه المدة، سيتم إلغاء الحجز تلقائيًا.", "confirmation");
        Tri("confirmation.confirmed_title", "Rezervasyonunuz Onaylandı!", "Your Reservation is Confirmed!", "تم تأكيد حجزك!", "confirmation");
        Tri("confirmation.confirmed_subtitle", "Ödemeniz alındı, rezervasyonunuz onaylandı. Sizi ağırlamaktan mutluluk duyacağız.", "Your payment has been received and your reservation is confirmed. We look forward to hosting you.", "تم استلام دفعتك وتأكيد حجزك. يسعدنا استضافتك.", "confirmation");
        Tri("confirmation.confirmed_subtitle_unpaid", "Rezervasyonunuz onaylandı. Sizi ağırlamaktan mutluluk duyacağız.", "Your reservation is confirmed. We look forward to hosting you.", "تم تأكيد حجزك. يسعدنا استضافتك.", "confirmation");
        Tri("confirmation.confirmed_note", "Rezervasyonunuz onaylanmıştır. Giriş gününüzde sizi karşılamaktan mutluluk duyacağız.", "Your reservation is confirmed. We look forward to welcoming you on your check-in day.", "تم تأكيد حجزك. يسعدنا استقبالك في يوم تسجيل الوصول.", "confirmation");
        Tri("confirmation.paid_label", "Ödenen", "Paid", "المدفوع", "confirmation");

        // ── EMAIL ─────────────────────────────────────────────────────────
        Tri("email.new_reservation.title_confirmed", "Rezervasyonunuz Onaylandı!", "Your Reservation is Confirmed!", "تم تأكيد حجزك!", "email");
        Tri("email.new_reservation.message_confirmed", "Ödemeniz alındı, sizi ağırlamaktan mutluluk duyacağız.", "Your payment has been received, we look forward to hosting you.", "تم استلام دفعتك، يسعدنا استضافتك.", "email");
        Tri("email.new_reservation.message_confirmed_unpaid", "Rezervasyonunuz onaylandı, sizi ağırlamaktan mutluluk duyacağız.", "Your reservation is confirmed, we look forward to hosting you.", "تم تأكيد حجزك، يسعدنا استضافتك.", "email");

        // ── PDF ───────────────────────────────────────────────────────────
        Tri("pdf.title", "Rezervasyon Onayı", "Reservation Confirmation", "تأكيد الحجز", "pdf");
        Tri("pdf.download_button", "Rezervasyon Onayını İndir (PDF)", "Download Confirmation (PDF)", "تحميل التأكيد (PDF)", "pdf");
        Tri("pdf.view_all_rooms", "Tüm odalarımızı görüntüleyin", "View all our rooms", "شاهد جميع غرفنا", "pdf");

        // ── WHATSAPP ──────────────────────────────────────────────────────
        Tri("whatsapp.request_button", "WhatsApp'tan Talep Et", "Request via WhatsApp", "اطلب عبر واتساب", "confirmation");
        Tri("whatsapp.request_message", "Merhaba, #RES-{0} numaralı rezervasyonumun onay belgesini WhatsApp üzerinden alabilir miyim?\n{1}", "Hello, could I receive the confirmation document for my reservation #RES-{0} via WhatsApp?\n{1}", "مرحبًا، هل يمكنني الحصول على مستند تأكيد حجزي رقم #RES-{0} عبر واتساب؟\n{1}", "confirmation");

        // ── ENUM: ÖDEME YÖNTEMİ ──────────────────────────────────────────
        Tri("enum.payment.cash", "Nakit Ödeme", "Cash", "نقدي", "enum");
        Tri("enum.payment.banktransfer", "Banka Havalesi", "Bank Transfer", "حوالة بنكية", "enum");
        Tri("enum.payment.bookingpayment", "Booking.com Ödeme", "Booking.com Payment", "دفع عبر Booking.com", "enum");
        Tri("enum.payment.airbnbpayment", "Airbnb Ödeme", "Airbnb Payment", "دفع عبر Airbnb", "enum");
        Tri("enum.payment.hotelspayment", "Hotels.com Ödeme", "Hotels.com Payment", "دفع عبر Hotels.com", "enum");
        Tri("enum.payment.westernunion", "Western Union", "Western Union", "ويسترن يونيون", "enum");
        Tri("enum.payment.creditcard", "Kredi Kartı", "Credit Card", "بطاقة ائتمان", "enum");
        Tri("enum.payment.other", "Diğer", "Other", "أخرى", "enum");

        // ── ENUM: REZERVASYON DURUMU ──────────────────────────────────────
        Tri("enum.status.pending", "Onay Bekliyor", "Pending", "قيد الانتظار", "enum");
        Tri("enum.status.confirmed", "Onaylandı", "Confirmed", "مؤكد", "enum");
        Tri("enum.status.checkedin", "Giriş Yapıldı", "Checked In", "تم تسجيل الوصول", "enum");
        Tri("enum.status.checkedout", "Çıkış Yapıldı", "Checked Out", "تم تسجيل المغادرة", "enum");
        Tri("enum.status.cancelled", "İptal Edildi", "Cancelled", "ملغى", "enum");
        Tri("enum.status.noshow", "Gelmedi", "No-show", "لم يحضر", "enum");
        Tri("enum.status.unknown", "Bilinmiyor", "Unknown", "غير معروف", "enum");

        // ── ENUM: REZERVASYON KAYNAĞI ─────────────────────────────────────
        Tri("enum.source.direct", "Web Sitesi", "Website", "الموقع الإلكتروني", "enum");
        Tri("enum.source.booking", "Booking.com", "Booking.com", "Booking.com", "enum");
        Tri("enum.source.airbnb", "Airbnb", "Airbnb", "Airbnb", "enum");
        Tri("enum.source.referral", "Referans", "Referral", "إحالة", "enum");
        Tri("enum.source.hotels", "Hotels.com", "Hotels.com", "Hotels.com", "enum");
        Tri("enum.source.other", "Diğer", "Other", "أخرى", "enum");

        // ── VALİDASYON ────────────────────────────────────────────────────
        Tri("validation.select_villa", "Lütfen bir oda seçin.", "Please select a room.", "يرجى اختيار غرفة.", "validation");
        Tri("validation.name_required", "Ad Soyad zorunludur.", "Full name is required.", "الاسم الكامل مطلوب.", "validation");
        Tri("validation.checkin_required", "Geçerli bir giriş tarihi seçin.", "Please select a valid check-in date.", "يرجى اختيار تاريخ وصول صالح.", "validation");
        Tri("validation.checkout_required", "Çıkış tarihi giriş tarihinden sonra olmalıdır.", "Check-out date must be after check-in date.", "يجب أن يكون تاريخ المغادرة بعد تاريخ الوصول.", "validation");
        Tri("validation.guest_count_range", "Kişi sayısı 1-8 arasında olmalıdır.", "Guest count must be between 1 and 8.", "يجب أن يكون عدد الضيوف بين 1 و 8.", "validation");
        Tri("validation.child_count_range", "Çocuk sayısı izin verilen aralığın dışında.", "Child count is outside the allowed range.", "عدد الأطفال خارج النطاق المسموح.", "validation");
        Tri("validation.invalid_occupancy", "Yetişkin ve çocuk sayısı oda kapasitesini aşıyor.", "The number of adults and children exceeds room capacity.", "يتجاوز عدد البالغين والأطفال سعة الغرفة.", "validation");
        Tri("validation.phone_required", "Telefon numarası zorunludur.", "Phone number is required.", "رقم الهاتف مطلوب.", "validation");
        Tri("validation.phone_invalid", "Geçerli bir telefon numarası girin.", "Please enter a valid phone number.", "يرجى إدخال رقم هاتف صالح.", "validation");
        // Rezervasyon telefonu: yalnız "geçersiz" demek yerine beklenen biçimi söyler (GuestPhoneRule).
        Tri("validation.phone_format",
            "Telefonu alan koduyla 10 hane yazın (ör. 0532 123 45 67 veya 0242 123 45 67). Yurt dışı numarasında başa + ve ülke kodunu ekleyin.",
            "Enter the number with its country code, e.g. +44 20 7946 0958 (8 to 15 digits).",
            "أدخل الرقم مع رمز الدولة، مثل ‎+44 20 7946 0958 (من 8 إلى 15 رقمًا).", "validation");
        Tri("validation.email_invalid", "Geçerli bir e-posta adresi girin.", "Please enter a valid email address.", "يرجى إدخال بريد إلكتروني صالح.", "validation");
        Tri("validation.contact_required", "Telefon veya e-posta adresinizden en az birini girmeniz gerekmektedir.", "Please provide at least a phone number or an email address.", "يرجى تقديم رقم هاتف أو بريد إلكتروني على الأقل.", "validation");
        Tri("validation.villa_not_found", "Oda bulunamadı.", "Room not found.", "الغرفة غير موجودة.", "validation");
        Tri("validation.invalid_dates", "Geçersiz tarih aralığı.", "Invalid date range.", "نطاق تاريخ غير صالح.", "validation");

        // ── REZERVASYON FORMU ─────────────────────────────────────────────
        Tri("reservation.continue", "Devam Et", "Continue", "متابعة", "reservation");
        Tri("reservation.adult_count", "Yetişkin Sayısı", "Adults", "عدد البالغين", "reservation");
        Tri("reservation.child_count", "Çocuk Sayısı", "Children", "عدد الأطفال", "reservation");
        Tri("reservation.child_age_help", "0-{0} yaş arası çocuk olarak kabul edilir.", "Ages 0-{0} are considered children.", "تُعد الأعمار من 0 إلى {0} أطفالاً.", "reservation");
        Tri("reservation.select_placeholder", "Seçiniz...", "Select...", "اختر...", "reservation");
        Tri("reservation.guest_email", "E-posta", "Email", "البريد الإلكتروني", "reservation");
        Tri("reservation.nights", "Gece Sayısı", "Nights", "عدد الليالي", "reservation");
        Tri("reservation.subtitle", "Hızlı ve güvenli rezervasyon yapın", "Quick and secure reservation", "حجز سريع وآمن", "reservation");
        Tri("reservation.info_title", "Bilgilendirme", "Information", "معلومات", "reservation");
        Tri("reservation.suggested_dates_prefix", "Önerilen tarihler:", "Suggested dates:", "التواريخ المقترحة:", "reservation");
        Tri("reservation.villa", "Oda", "Room", "الغرفة", "reservation");
        Tri("reservation.villa_selection", "Oda Seçimi", "Room Selection", "اختيار الغرفة", "reservation");
        Tri("reservation.dates", "Tarihler", "Dates", "التواريخ", "reservation");
        Tri("reservation.guest_info", "Misafir Bilgileri", "Guest Information", "معلومات الضيف", "reservation");
        Tri("reservation.payment", "Ödeme", "Payment", "الدفع", "reservation");
        Tri("reservation.avg_price", "Ort. Gecelik", "Avg. Nightly", "متوسط الليلة", "reservation");
        Tri("reservation.seasonal_applied", "Sezonluk fiyat uygulandı", "Seasonal price applied", "تم تطبيق سعر موسمي", "reservation");
        Tri("reservation.extra_guest_fee", "Ekstra Kişi Ücreti", "Extra Guest Fee", "رسوم الضيف الإضافي", "reservation");
        Tri("reservation.breakfast", "Kahvaltı Dahil", "Breakfast Included", "شامل وجبة الإفطار", "reservation");
        Tri("reservation.js_available", "Müsait", "Available", "متاح", "reservation");
        Tri("reservation.js_unavailable", "Müsait Değil", "Not Available", "غير متاح", "reservation");
        Tri("reservation.submitting", "Gönderiliyor...", "Submitting...", "جاري الإرسال...", "reservation");
        Tri("reservation.submit_error", "Bir hata oluştu, lütfen tekrar deneyin.", "An error occurred, please try again.", "حدث خطأ، يرجى المحاولة مرة أخرى.", "reservation");
        Tri("reservation.guest_name_placeholder", "Ad ve soyadınız", "Your full name", "اسمك الكامل", "reservation");
        Tri("reservation.guest_email_placeholder", "ornek@email.com", "example@email.com", "example@email.com", "reservation");
        Tri("reservation.passport_number", "Pasaport No", "Passport Number", "رقم جواز السفر", "reservation");
        Tri("reservation.passport_placeholder", "Pasaport numaranız (opsiyonel)", "Your passport number (optional)", "رقم جواز سفرك (اختياري)", "reservation");
        Tri("reservation.passport_help", "İsteğe bağlı — check-in sürecinizi hızlandırmak için paylaşabilirsiniz.", "Optional — sharing it can speed up your check-in.", "اختياري — مشاركته يمكن أن تسرّع عملية تسجيل الوصول.", "reservation");
        Tri("reservation.contact_required_hint", "Lütfen telefon veya e-posta adresinizden en az birini girin.", "Please provide at least a phone number or an email address.", "يرجى تقديم رقم هاتف أو بريد إلكتروني على الأقل.", "reservation");

        // ── EK HİZMETLER ─────────────────────────────────────────────────
        Tri("reservation.extra_services", "Ek Hizmetler", "Extra Services", "الخدمات الإضافية", "reservation");
        Tri("reservation.no_extra_services", "Bu oda için ek hizmet bulunmuyor.", "No extra services available for this room.", "لا توجد خدمات إضافية لهذه الغرفة.", "reservation");
        Tri("reservation.select_room_first", "Önce oda seçin.", "Please select a room first.", "الرجاء اختيار غرفة أولاً.", "reservation");
        Tri("reservation.per_person_per_night", "kişi/gece", "per person/night", "لكل شخص/ليلة", "reservation");
        Tri("reservation.fixed_per_reservation", "sabit", "fixed", "ثابت", "reservation");


        // ── ODA ÖZELLİKLERİ ──────────────────────────────────────────────
        Tri("rooms.features", "Oda Özellikleri", "Room Features", "ميزات الغرفة", "rooms");
        Tri("rooms.checkin_time", "Giriş Saati", "Check-in Time", "وقت الوصول", "rooms");
        Tri("rooms.checkout_time", "Çıkış Saati", "Check-out Time", "وقت المغادرة", "rooms");
        Tri("rooms.payment_methods", "Ödeme Yöntemleri", "Payment Methods", "طرق الدفع", "rooms");
        Tri("rooms.cancellation_policy", "Ücretsiz iptal — girişten 48 saat öncesine kadar", "Free cancellation — up to 48 hours before check-in", "إلغاء مجاني — حتى 48 ساعة قبل الوصول", "rooms");
        Tri("rooms.no_rooms", "Şu anda müsait oda bulunmuyor.", "No rooms available at the moment.", "لا توجد غرف متاحة في الوقت الحالي.", "rooms");


        // ── KODDA KULLANILAN EKSİK DEFAULT ÇEVİRİLER ─────────────────────
        Tri("confirmation.received", "Rezervasyonunuz Alındı", "Reservation Received", "تم استلام حجزك", "confirmation");
        Tri("confirmation.success", "Rezervasyon talebiniz başarıyla oluşturuldu.", "Your reservation request has been created successfully.", "تم إنشاء طلب الحجز بنجاح.", "confirmation");
        Tri("confirmation.thanks", "Teşekkürler", "Thank you", "شكراً لك", "confirmation");
        Tri("confirmation.message", "Rezervasyon bilgileriniz aşağıdadır.", "Your reservation details are below.", "تفاصيل حجزك أدناه.", "confirmation");
        Tri("confirmation.reservation_no", "Rezervasyon No", "Reservation No", "رقم الحجز", "confirmation");
        Tri("confirmation.note", "Rezervasyonunuzla ilgili bilgilendirme için sizinle iletişime geçilecektir.", "We will contact you with information about your reservation.", "سنتواصل معك بخصوص معلومات الحجز.", "confirmation");
        Tri("confirmation.back_home", "Ana Sayfaya Dön", "Back to Home", "العودة للرئيسية", "confirmation");
        Tri("email.field.villa", "Oda", "Room", "الغرفة", "email");
        Tri("reservation.payment_method", "Ödeme Yöntemi", "Payment Method", "طريقة الدفع", "reservation");
        Tri("validation.payment_method_required", "Lütfen bir ödeme yöntemi seçin.", "Please select a payment method.", "يرجى اختيار طريقة الدفع.", "validation");

        Tri("footer.address", "Adres", "Address", "العنوان", "footer");
        Tri("footer.phone", "Telefon", "Phone", "الهاتف", "footer");
        Tri("footer.email", "E-posta", "Email", "البريد الإلكتروني", "footer");
        Tri("footer.instagram", "Instagram", "Instagram", "إنستغرام", "footer");

        Tri("home.contact.title", "İletişim", "Contact", "اتصل بنا", "home");
        Tri("home.cta.title", "Konforlu bir konaklama için rezervasyon yapın", "Book your comfortable stay", "احجز إقامة مريحة", "home");
        Tri("home.cta.subtitle", "Size en uygun odayı seçin ve rezervasyonunuzu kolayca oluşturun.", "Choose the room that suits you and create your reservation easily.", "اختر الغرفة المناسبة وأنشئ حجزك بسهولة.", "home");
        Tri("home.about.experience", "Deneyim", "Experience", "خبرة", "home");
        Tri("home.about.villas", "Oda", "Rooms", "غرف", "home");
        Tri("home.about.guests", "Misafir", "Guests", "ضيوف", "home");
        Tri("home.about.rating", "Memnuniyet", "Satisfaction", "الرضا", "home");
        Tri("home.features.nature_desc", "Huzurlu ve doğal bir ortamda konaklama.", "A peaceful stay in a natural setting.", "إقامة هادئة وسط الطبيعة.", "home");
        Tri("home.features.villas", "Konforlu Odalar", "Comfortable Rooms", "غرف مريحة", "home");
        Tri("home.features.villas_desc", "Aileler ve misafirler için özenle hazırlanmış odalar.", "Carefully prepared rooms for families and guests.", "غرف معدة بعناية للعائلات والضيوف.", "home");
        Tri("home.features.breakfast_desc", "Güne keyifli bir kahvaltı ile başlayın.", "Start the day with a pleasant breakfast.", "ابدأ يومك بفطور ممتع.", "home");

        Tri("rooms.available", "Müsait", "Available", "متاح", "rooms");
        Tri("rooms.occupied", "Dolu", "Occupied", "مشغول", "rooms");

        // ── COMMON EKSİKLER ───────────────────────────────────────────────
        Tri("common.login", "Giriş", "Login", "تسجيل الدخول", "common");
        Tri("common.call", "Ara", "Call", "اتصل", "common");
        Tri("common.previous", "Önceki", "Previous", "السابق", "common");

        // ── MİSAFİR ÜST MENÜSÜ (docs/GUEST_HEADER_EFFECTS.md) ─────────────
        Tri("nav.main_menu", "Ana menü", "Main menu", "القائمة الرئيسية", "navigation");
        Tri("nav.explore", "Keşfet", "Explore", "استكشف", "navigation");
        Tri("nav.menu", "Menü", "Menu", "القائمة", "navigation");
        Tri("nav.book_short", "Rezervasyon", "Book", "احجز", "navigation");
        Tri("nav.back_to_top", "Başa dön", "Back to top", "العودة إلى الأعلى", "navigation");

        // ── HERITAGE CMS SAYFALARI VE GALERİ ────────────────────────────────
        Tri("page.untranslated_note",
            "Bu sayfanın bu dildeki karşılığı henüz girilmemiştir; özgün metin gösteriliyor.",
            "This page is not available in your language yet; the original text is shown.",
            "هذه الصفحة غير متوفرة بلغتك بعد؛ يُعرض النص الأصلي.",
            "page");
        Tri("gallery.filter.label", "Galeri kategorileri", "Gallery categories", "فئات المعرض", "gallery");
        Tri("gallery.filter.all", "Tümü", "All", "الكل", "gallery");
        Tri("gallery.category.room", "Odalar", "Rooms", "الغرف", "gallery");
        Tri("gallery.category.hotel", "Otel", "Hotel", "الفندق", "gallery");
        Tri("gallery.category.surroundings", "Çevre", "Surroundings", "المنطقة المحيطة", "gallery");
        Tri("home.gallery.title", "Bir Bakışta Otelimiz", "Our Hotel at a Glance", "فندقنا في لمحة", "home");
        Tri("home.gallery.view_all", "Tümünü Gör", "View All", "عرض الكل", "home");
        Tri("home.video.title", "Tanıtım filmi", "Hotel film", "فيلم الفندق", "home");
        Tri("home.search.children", "Çocuk", "Children", "الأطفال", "home");
        // Heritage ön yüz başlıkları (son kelime TitleAccent ile vurgulanır).
        Tri("home.rooms.title", "Odalarımız", "Our Rooms", "غرفنا", "home");
        Tri("home.rooms.subtitle", "Konforunuz İçin Tasarlandı", "Designed for Your Comfort", "صُممت لراحتك", "home");
        Tri("home.search.button", "Müsaitlik Ara", "Check Availability", "تحقق من التوفر", "home");
        // Heritage oda listesi/detayı (oda tipi grupları, konaklama koşulları, takvimden tarih seçimi).
        Tri("rooms.area", "Alan", "Area", "المساحة", "rooms");
        Tri("rooms.bed_layout", "Yatak Düzeni", "Bed Layout", "ترتيب الأسرّة", "rooms");
        Tri("rooms.view", "Manzara", "View", "الإطلالة", "rooms");
        Tri("rooms.pets", "Evcil Hayvan", "Pets", "الحيوانات الأليفة", "rooms");
        Tri("rooms.pets_allowed", "Kabul ediliyor", "Allowed", "مسموح", "rooms");
        Tri("rooms.pets_not_allowed", "Kabul edilmiyor", "Not allowed", "غير مسموح", "rooms");
        Tri("rooms.smoking", "Sigara", "Smoking", "التدخين", "rooms");
        Tri("rooms.smoking_allowed", "İçilebilir", "Allowed", "مسموح", "rooms");
        Tri("rooms.smoking_not_allowed", "İçilmez", "Non-smoking", "غير مسموح", "rooms");
        Tri("rooms.price_includes_breakfast", "Kahvaltı dahil", "Breakfast included", "يشمل الإفطار", "rooms");
        Tri("rooms.closed", "Kapalı", "Closed", "مغلق", "rooms");
        Tri("rooms.select_dates_hint", "Giriş ve çıkış tarihini takvimden seçin.",
            "Select your check-in and check-out dates on the calendar.", "اختر تاريخي الوصول والمغادرة من التقويم.", "rooms");
        Tri("rooms.select_checkout_hint", "Şimdi çıkış tarihini seçin.",
            "Now select your check-out date.", "اختر الآن تاريخ المغادرة.", "rooms");
        Tri("rooms.range_unavailable", "Seçtiğiniz aralıkta dolu gece var. Lütfen başka tarihler seçin.",
            "Some nights in this range are not available. Please choose other dates.",
            "بعض الليالي في هذه الفترة غير متاحة. يرجى اختيار تواريخ أخرى.", "rooms");
        Tri("rooms.clear_dates", "Temizle", "Clear", "مسح", "rooms");
        Tri("rooms.other_rooms", "Diğer odalar", "Other rooms", "غرف أخرى", "rooms");

        // ── İPTAL / ÖN ÖDEME KOŞULU (Heritage) ──────────────────────────────
        // {0}/{1} yer tutucuları CancellationPolicyService doldurur — çeviriyi düzenlerken yer tutucuları KORU.
        Tri("policy.title", "İptal ve Ön Ödeme Koşulları", "Cancellation & Prepayment Terms", "شروط الإلغاء والدفع المسبق", "policy");
        Tri("policy.name_default", "Genel koşullar", "Standard terms", "الشروط العامة", "policy");
        Tri("policy.name_group", "Grup rezervasyonu", "Group booking", "حجز جماعي", "policy");
        Tri("policy.name_season", "Sezon koşulları", "Seasonal terms", "شروط الموسم", "policy");
        Tri("policy.free_until",
            "Girişten {0} gün öncesine kadar ({1}) ücretsiz iptal.",
            "Free cancellation until {0} days before check-in ({1}).",
            "إلغاء مجاني حتى {0} يوماً قبل الوصول ({1}).", "policy");
        Tri("policy.free_until_checkin",
            "Giriş gününe kadar ücretsiz iptal.",
            "Free cancellation until the check-in day.",
            "إلغاء مجاني حتى يوم الوصول.", "policy");
        Tri("policy.no_free",
            "Girişe {0} günden az kaldığı için bu rezervasyonda ücretsiz iptal hakkı bulunmuyor.",
            "Less than {0} days remain before check-in, so this booking has no free cancellation.",
            "بقي أقل من {0} يوماً على الوصول، لذا لا يشمل هذا الحجز إلغاءً مجانياً.", "policy");
        Tri("policy.prepayment",
            "Ön ödeme: {0} gecelik konaklama bedeli.",
            "Prepayment: the cost of {0} night(s).",
            "الدفع المسبق: قيمة {0} ليلة.", "policy");
        Tri("policy.prepayment_amount",
            "Ön ödeme: {0} gecelik konaklama bedeli ({1}).",
            "Prepayment: the cost of {0} night(s) ({1}).",
            "الدفع المسبق: قيمة {0} ليلة ({1}).", "policy");
        Tri("policy.group",
            "{0} kişi ve üzeri grup rezervasyonudur.",
            "This is a group booking ({0} guests or more).",
            "هذا حجز جماعي ({0} ضيوف أو أكثر).", "policy");
        Tri("policy.group_compensation",
            "Girişe {0} günden az kala yapılan iptallerde {1} oranında tazminat uygulanır.",
            "Cancellations made less than {0} days before check-in are subject to {1} compensation.",
            "الإلغاءات قبل أقل من {0} يوماً من الوصول تخضع لتعويض بنسبة {1}.", "policy");
        Tri("policy.noshow",
            "Gelmeme (no-show) durumunda en fazla {0} gecelik bedel tahsil edilir.",
            "In case of a no-show, at most {0} night(s) will be charged.",
            "في حال عدم الحضور، يتم تحصيل ما لا يزيد عن {0} ليلة.", "policy");
        Tri("rooms.cancellation_varies",
            "İptal ve ön ödeme koşulları sezona göre değişir; tarih seçtiğinizde tam koşul gösterilir.",
            "Cancellation and prepayment terms vary by season; the exact terms are shown once you pick your dates.",
            "تختلف شروط الإلغاء والدفع المسبق حسب الموسم؛ تظهر الشروط الدقيقة عند اختيار التواريخ.", "rooms");
        Tri("policy.frozen_note",
            "Bu koşullar rezervasyonunuz oluşturulduğu anda kaydedilmiştir.",
            "These terms were recorded when your booking was created.",
            "تم تسجيل هذه الشروط عند إنشاء حجزك.", "policy");
        Tri("policy.prepayment_total", "Toplam ön ödeme (tüm odalar)", "Total prepayment (all rooms)", "إجمالي الدفع المسبق (جميع الغرف)", "policy");
        // Grupta oda başına kısa koşul (RoomPolicySummary, fiyat testi H2): "{tarih} tarihine kadar ücretsiz iptal · ön ödeme ₺X".
        Tri("policy.room_free_until", "{0} tarihine kadar ücretsiz iptal", "Free cancellation until {0}", "إلغاء مجاني حتى {0}", "policy");
        Tri("policy.room_no_free", "Ücretsiz iptal yok", "No free cancellation", "لا يوجد إلغاء مجاني", "policy");
        Tri("policy.room_prepayment", "ön ödeme {0}", "prepayment {0}", "دفع مسبق {0}", "policy");

        // ── HERITAGE FİYAT PLANLARI ─────────────────────────────────────────
        // {0} yer tutucusunu CancellationPolicyService / form betiği doldurur — çeviriyi düzenlerken KORU.
        Tri("rateplan.standard", "Standart", "Standard", "قياسي", "rateplan");
        Tri("rateplan.generic", "Özel fiyat", "Special rate", "سعر خاص", "rateplan");
        Tri("rateplan.generic_non_refundable", "İade edilmez fiyat", "Non-refundable rate", "سعر غير قابل للاسترداد", "rateplan");
        Tri("rateplan.choose", "Fiyat seçeneği", "Rate option", "خيار السعر", "rateplan");
        Tri("rateplan.non_refundable_badge", "İade edilmez", "Non-refundable", "غير قابل للاسترداد", "rateplan");
        Tri("rateplan.standard_terms", "Sezon iptal koşulları", "Standard cancellation terms", "شروط الإلغاء المعتادة", "rateplan");
        Tri("rateplan.discount", "%{0} indirim", "{0}% off", "خصم {0}%", "rateplan");
        Tri("rateplan.surcharge", "%{0} fark", "{0}% extra", "زيادة {0}%", "rateplan");
        Tri("rateplan.line", "Fiyat seçeneği: {0}", "Rate option: {0}", "خيار السعر: {0}", "rateplan");
        // ── PANSİYON TİPLERİ (docs/RATE_PLAN_BOARD_TYPES.md) — anahtar adları BoardTypes.Code ile aynı ──
        Tri("board.room_only", "Sadece Oda", "Room only", "الغرفة فقط", "rateplan");
        Tri("board.room_only_desc", "Öğün dahil değil", "No meals included", "لا تشمل وجبات", "rateplan");
        Tri("board.bed_and_breakfast", "Oda + Kahvaltı", "Bed & breakfast", "مبيت وإفطار", "rateplan");
        Tri("board.bed_and_breakfast_desc", "Kahvaltı dahil", "Breakfast included", "يشمل الإفطار", "rateplan");
        Tri("board.half_board", "Yarım Pansiyon", "Half board", "نصف إقامة", "rateplan");
        Tri("board.half_board_desc", "Kahvaltı ve akşam yemeği", "Breakfast and dinner", "الإفطار والعشاء", "rateplan");
        Tri("board.full_board", "Tam Pansiyon", "Full board", "إقامة كاملة", "rateplan");
        Tri("board.full_board_desc", "Kahvaltı, öğle ve akşam yemeği", "Breakfast, lunch and dinner", "الإفطار والغداء والعشاء", "rateplan");
        Tri("board.all_inclusive", "Her Şey Dahil", "All inclusive", "شامل كليًا", "rateplan");
        Tri("board.all_inclusive_desc", "Tüm öğünler ve otelin belirlediği içecekler", "All meals and selected drinks", "جميع الوجبات والمشروبات المحددة", "rateplan");
        Tri("board.label", "Pansiyon", "Meal plan", "نظام الوجبات", "rateplan");
        Tri("board.legacy_breakfast", "Kahvaltı dahil", "Breakfast included", "يشمل الإفطار", "rateplan");
        Tri("policy.non_refundable", "Bu fiyat iade edilmez; iptal, değişiklik ya da gelmeme durumunda ödenen tutar geri ödenmez.", "This rate is non-refundable; the amount paid is not refunded for cancellation, changes or no-show.", "هذا السعر غير قابل للاسترداد؛ لا يُعاد المبلغ المدفوع في حال الإلغاء أو التعديل أو عدم الحضور.", "policy");
        Tri("policy.prepayment_full", "Ön ödeme: konaklamanın tamamı ({0}).", "Prepayment: the full stay ({0}).", "الدفع المسبق: كامل الإقامة ({0}).", "policy");
        // ── HERITAGE KALIŞ KURALLARI ({0} oda adı, {1} tarih ya da gece sayısı) ──
        Tri("reservation.err.min_stay", "{0} için bu tarihlerde en az {1} gece konaklama gerekir.", "{0} requires a minimum stay of {1} nights for these dates.", "تتطلب {0} إقامة لا تقل عن {1} ليالٍ في هذه التواريخ.", "reservation");
        Tri("reservation.err.closed_arrival", "{0} için {1} tarihinde giriş yapılamaz.", "Check-in is not available for {0} on {1}.", "لا يتوفر تسجيل الوصول في {0} بتاريخ {1}.", "reservation");
        Tri("reservation.err.closed_departure", "{0} için {1} tarihinde çıkış yapılamaz.", "Check-out is not available for {0} on {1}.", "لا تتوفر المغادرة في {0} بتاريخ {1}.", "reservation");
        Tri("reservation.err.max_stay", "{0} için bu tarihlerde en fazla {1} gece konaklanabilir.", "{0} allows a maximum stay of {1} nights for these dates.", "تسمح {0} بإقامة لا تزيد عن {1} ليالٍ في هذه التواريخ.", "reservation");
        Tri("reservation.err.stop_sell", "{0} için {1} gecesi satışa kapalı.", "{0} is not available for sale on the night of {1}.", "{0} غير متاحة للبيع في ليلة {1}.", "reservation");
        // ── HERITAGE VERGİ DÖKÜMÜ (TaxPolicy / TaxLines); {0} = oran ──
        Tri("tax.title", "Vergi dökümü", "Tax breakdown", "تفاصيل الضرائب", "tax");
        Tri("tax.net", "Konaklama bedeli (vergiler hariç)", "Accommodation (excl. taxes)", "الإقامة (بدون الضرائب)", "tax");
        Tri("tax.vat", "KDV (%{0})", "VAT ({0}%)", "ضريبة القيمة المضافة ({0}%)", "tax");
        Tri("tax.accommodation_tax", "Konaklama vergisi (%{0})", "Accommodation tax ({0}%)", "ضريبة الإقامة ({0}%)", "tax");
        Tri("tax.extras", "Ek hizmetler (vergiler dahil)", "Extra services (taxes included)", "الخدمات الإضافية (شاملة الضرائب)", "tax");
        Tri("rooms.price_includes_taxes", "Vergiler dahil", "Taxes included", "شامل الضرائب", "rooms");
        Tri("reservation.err.rate_plan_unavailable", "Seçilen fiyat seçeneği artık sunulmuyor. Lütfen yeniden seçin.", "The selected rate option is no longer offered. Please choose again.", "خيار السعر المحدد لم يعد متاحًا. يرجى الاختيار مرة أخرى.", "reservation");
        // ── HERITAGE KARTLA KAPORA VE KART ÖDEMESİ DURUMU (satış 5b) ──
        Tri("confirmation.prepayment_button", "Ön ödeme ile kesinleştir: {0} gece ({1})", "Secure with prepayment: {0} night(s) ({1})", "أكّد بدفعة مقدمة: {0} ليلة ({1})", "confirmation");
        // Grupta odaların ön ödeme gecesi farklıysa (biri 1 gece, biri iade edilmez) gece yazılmaz (fiyat testi H2).
        Tri("confirmation.prepayment_button_amount", "Ön ödeme ile kesinleştir ({0})", "Secure with prepayment ({0})", "أكّد بدفعة مقدمة ({0})", "confirmation");
        // Ürün kararı 04.11.2026 (B4): ön ödemenin altındaki kısmi ödeme rezervasyonu kesinleştirmez. {0} ödenen, {1} kalan ön ödeme.
        Tri("confirmation.deposit_shortfall_note", "Ödemeniz alındı: {0}. Rezervasyonunuzun kesinleşmesi için kalan ön ödeme: {1}.", "Your payment was received: {0}. Remaining prepayment to confirm your reservation: {1}.", "تم استلام دفعتك: {0}. الدفعة المقدمة المتبقية لتأكيد حجزك: {1}.", "confirmation");
        Tri("confirmation.prepayment_balance_note", "Kalan tutar girişte ödenir.", "The remaining balance is paid at check-in.", "يُدفع المبلغ المتبقي عند الوصول.", "confirmation");
        Tri("confirmation.card_failed_header", "Ödemeniz Tamamlanmadı", "Your Payment Was Not Completed", "لم تكتمل عملية الدفع", "confirmation");
        Tri("confirmation.card_failed_subtitle", "Rezervasyonunuz ödeme alınana kadar kesinleşmez.", "Your reservation is not confirmed until the payment is received.", "لن يتم تأكيد حجزك حتى يتم استلام الدفع.", "confirmation");
        Tri("confirmation.card_failed_title", "Ödeme onaylanmadı", "Payment was not approved", "لم تتم الموافقة على الدفع", "confirmation");
        // Hedefte "alınamadı" ödeme oturumu açılamadığında oluşur (banka reddi denemeyi beklemede bırakır); metin geneldir.
        Tri("confirmation.card_failed_text", "Ödeme başlatılamadı ya da tamamlanamadı. Bu denemede ödeme alınmadı; tekrar deneyebilirsiniz.", "The payment could not be started or completed. No payment was taken in this attempt; you can try again.", "تعذّر بدء الدفع أو إكماله. لم يتم تحصيل أي مبلغ في هذه المحاولة، ويمكنك المحاولة مرة أخرى.", "confirmation");
        Tri("confirmation.card_awaiting_title", "Ödeme bekleniyor", "Payment pending", "في انتظار الدفع", "confirmation");
        Tri("confirmation.card_awaiting_text", "Rezervasyonunuzu kesinleştirmek için kartla ödemeyi tamamlayın.", "Complete the card payment to confirm your reservation.", "أكمل الدفع بالبطاقة لتأكيد حجزك.", "confirmation");
        Tri("confirmation.card_deadline", "Ödeme saat {0} itibarıyla alınmamışsa rezervasyon otomatik olarak iptal edilir.", "If payment is not received by {0}, the reservation will be cancelled automatically.", "إذا لم يتم استلام الدفع بحلول الساعة {0}، سيتم إلغاء الحجز تلقائيًا.", "confirmation");
        Tri("confirmation.card_deadline_soon", "Ödeme alınmazsa rezervasyon kısa süre içinde otomatik olarak iptal edilir.", "If payment is not received, the reservation will be cancelled automatically shortly.", "إذا لم يتم استلام الدفع، سيتم إلغاء الحجز تلقائيًا قريبًا.", "confirmation");
        Tri("confirmation.card_checking_header", "Ödemeniz Kontrol Ediliyor", "Your Payment Is Being Checked", "جارٍ التحقق من دفعتك", "confirmation");
        Tri("confirmation.card_checking_text", "Ödemenizin sonucu bankadan teyit ediliyor. Lütfen tekrar ödeme yapmayın; sonuç kesinleşince size bilgi verilecek.", "The result of your payment is being confirmed with the bank. Please do not pay again; you will be informed once the result is final.", "يتم تأكيد نتيجة دفعتك مع البنك. يرجى عدم الدفع مرة أخرى؛ سيتم إبلاغك عند تأكيد النتيجة.", "confirmation");
        Tri("payment.retry_button", "Ödemeyi tekrar dene", "Try the payment again", "أعد محاولة الدفع", "payment");

        // ── HERITAGE İLETİŞİM FORMU VE YASAL SAYFALAR ───────────────────────
        Tri("contact.form_title", "Bize Yazın", "Write to Us", "راسلنا", "contact");
        Tri("contact.form_intro", "Sorularınız ve talepleriniz için formu doldurun; en kısa sürede dönüş yapalım.",
            "Send us your questions or requests and we will get back to you shortly.",
            "أرسل لنا أسئلتك أو طلباتك وسنرد عليك في أقرب وقت.", "contact");
        Tri("contact.name", "Ad Soyad", "Full name", "الاسم الكامل", "contact");
        Tri("contact.email", "E-posta", "Email", "البريد الإلكتروني", "contact");
        Tri("contact.phone", "Telefon (isteğe bağlı)", "Phone (optional)", "الهاتف (اختياري)", "contact");
        Tri("contact.message", "Mesajınız", "Your message", "رسالتك", "contact");
        Tri("contact.privacy_accept", "Bilgilerimin mesajıma yanıt verilmesi amacıyla işlenmesini kabul ediyorum.",
            "I agree that my details are processed to reply to my message.",
            "أوافق على معالجة بياناتي للرد على رسالتي.", "contact");
        Tri("contact.send", "Gönder", "Send", "إرسال", "contact");
        Tri("contact.sending", "Gönderiliyor…", "Sending…", "جارٍ الإرسال…", "contact");
        Tri("contact.sent", "Mesajınız alındı. En kısa sürede dönüş yapacağız.",
            "Your message has been received. We will get back to you shortly.",
            "تم استلام رسالتك. سنرد عليك في أقرب وقت.", "contact");
        Tri("contact.error", "Mesaj gönderilemedi. Lütfen biraz sonra tekrar deneyin.",
            "The message could not be sent. Please try again shortly.",
            "تعذر إرسال الرسالة. يرجى المحاولة مرة أخرى بعد قليل.", "contact");
        Tri("contact.message_required", "Lütfen mesajınızı yazın.", "Please write your message.", "يرجى كتابة رسالتك.", "contact");
        Tri("contact.privacy_required", "Göndermek için onay vermeniz gerekiyor.",
            "Please give your consent to send.", "يرجى تقديم موافقتك للإرسال.", "contact");
        Tri("contact.too_long", "Metin çok uzun.", "The text is too long.", "النص طويل جدًا.", "contact");
        Tri("home.map.open", "Google Maps'te Aç", "Open in Google Maps", "افتح في خرائط Google", "home");
        Tri("footer.legal", "Yasal", "Legal", "معلومات قانونية", "footer");
        Tri("footer.follow", "Bizi Takip Edin", "Follow Us", "تابعنا", "footer");
        Tri("cookie.banner.text", "Sitenin nasıl kullanıldığını ölçmek için isteğe bağlı analiz çerezleri (Google Analytics) kullanmak istiyoruz. Kabul etmezseniz bu çerezler yüklenmez; site aynı şekilde çalışır.", "We would like to use optional analytics cookies (Google Analytics) to measure how the site is used. If you decline, these cookies are not loaded and the site works the same.", "نود استخدام ملفات تعريف ارتباط تحليلية اختيارية (Google Analytics) لقياس كيفية استخدام الموقع. إذا رفضت، لن يتم تحميل هذه الملفات وسيعمل الموقع بالشكل نفسه.", "cookie");
        Tri("cookie.banner.accept", "Kabul et", "Accept", "قبول", "cookie");
        Tri("cookie.banner.reject", "Reddet", "Decline", "رفض", "cookie");
        Tri("cookie.banner.privacy", "Gizlilik Politikası", "Privacy Policy", "سياسة الخصوصية", "cookie");
        Tri("cookie.banner.title", "Çerez tercihi", "Cookie preference", "تفضيلات ملفات تعريف الارتباط", "cookie");
        Tri("cookie.settings", "Çerez Tercihleri", "Cookie Preferences", "تفضيلات ملفات تعريف الارتباط", "cookie");
        Tri("legal.privacy_title", "Gizlilik Politikası", "Privacy Policy", "سياسة الخصوصية", "legal");
        Tri("legal.distance_title", "Mesafeli Satış Sözleşmesi", "Distance Sales Agreement", "اتفاقية البيع عن بُعد", "legal");
        Tri("legal.cancellation_title", "İptal ve İade Şartları", "Cancellation & Refund Terms", "شروط الإلغاء والاسترداد", "legal");


        // ── HERITAGE REZERVASYON SİHİRBAZI (tasarım T2): wizard/rezervasyon/ödeme özeti/çocuk/kimlik metinleri ──
        Tri("payment.redirecting_to_bank", "Bankanın güvenli ödeme sayfasına yönlendiriliyorsunuz…", "Redirecting you to the bank's secure payment page…", "جارٍ تحويلك إلى صفحة الدفع الآمنة الخاصة بالبنك…", "payment");
        Tri("payment.continue_to_bank", "Banka ödeme sayfasına geç", "Continue to the bank payment page", "المتابعة إلى صفحة الدفع الخاصة بالبنك", "payment");
        Tri("payment.summary_intro", "Ödeme bilgilerinizi kontrol edin, ardından güvenli ödeme sayfasına geçin.", "Please check the payment details, then continue to the secure payment page.", "يرجى التحقق من تفاصيل الدفع، ثم المتابعة إلى صفحة الدفع الآمنة.", "payment");
        Tri("payment.summary_guest", "Misafir", "Guest", "الضيف", "payment");
        Tri("payment.summary_room", "Oda", "Room", "الغرفة", "payment");
        Tri("payment.summary_rooms", "{0} oda", "{0} rooms", "{0} غرف", "payment");
        Tri("payment.summary_dates", "Tarihler", "Dates", "التواريخ", "payment");
        Tri("payment.summary_total", "Rezervasyon toplamı", "Reservation total", "إجمالي الحجز", "payment");
        Tri("payment.summary_paid", "Ödenen", "Paid", "المدفوع", "payment");
        Tri("payment.summary_payment", "Ödeme", "Payment", "الدفعة", "payment");
        Tri("payment.summary_kind_full", "Kalan tutarın tamamı", "Full remaining balance", "كامل الرصيد المتبقي", "payment");
        Tri("payment.summary_kind_prepayment", "Ön ödeme (kapora)", "Prepayment (deposit)", "دفعة مقدمة (عربون)", "payment");
        Tri("child.age_upto", "{0} yaş ve altı", "Age {0} and under", "بعمر {0} سنوات وأقل", "child");
        Tri("child.age_label", "{0}. çocuğun yaşı", "Age of child {0}", "عمر الطفل {0}", "child");
        Tri("child.age_placeholder", "Yaş seçin", "Select age", "اختر العمر", "child");
        Tri("child.age_option", "{0} yaş", "{0} yrs", "{0} سنوات", "child");
        Tri("child.band_free", "{0} yaş: ücretsiz", "Age {0}: free", "العمر {0}: مجانًا", "child");
        Tri("child.band_paid", "{0} yaş: ücretli", "Age {0}: charged", "العمر {0}: برسوم", "child");
        Tri("child.fee", "Çocuk ücreti", "Child fee", "رسوم الأطفال", "child");
        Tri("child.ages_summary", "Yaşlar: {0}", "Ages: {0}", "الأعمار: {0}", "child");
        Tri("reservation.err.child_ages_required", "Lütfen her çocuğun yaşını seçin.", "Please select the age of each child.", "يرجى اختيار عمر كل طفل.", "reservation");
        Tri("reservation.err.child_age_range", "Çocuk yaşı 0–{0} arasında olmalı; {1} yaş ve üzeri kişi sayısına eklenir.", "A child's age must be between 0 and {0}; ages {1} and over are added to the guest count.", "يجب أن يكون عمر الطفل بين 0 و{0}؛ من عمر {1} فأكثر يُضاف إلى عدد الضيوف.", "reservation");
        Tri("reservation.err.children_limit", "{0} odasına en fazla {1} çocuk eklenebilir.", "At most {1} children can be added to {0}.", "يمكن إضافة {1} أطفال كحد أقصى إلى {0}.", "reservation");
        Tri("reservation.err.children_limit_none", "{0} odasına çocuk eklenemez.", "Children cannot be added to {0}.", "لا يمكن إضافة أطفال إلى {0}.", "reservation");
        Tri("payment.summary_kind_custom", "Kapora / ön ödeme", "Deposit / advance payment", "دفعة مقدمة", "payment");
        Tri("payment.summary_amount", "Ödenecek tutar", "Amount to pay", "المبلغ المستحق", "payment");
        Tri("payment.summary_continue", "Ödemeye geç", "Continue to payment", "المتابعة إلى الدفع", "payment");
        Tri("payment.summary_secure_note", "Kart bilgilerinizi bir sonraki adımda ödeme kuruluşunun güvenli sayfasına girersiniz; kart bilgileriniz bize ulaşmaz.", "You will enter your card details on the payment provider's secure page in the next step; we never receive your card details.", "ستدخل بيانات بطاقتك في الخطوة التالية على صفحة مزوّد الدفع الآمنة؛ لا تصلنا بيانات بطاقتك.", "payment");
        Tri("payment.summary_back", "Rezervasyonuma dön", "Back to my reservation", "العودة إلى حجزي", "payment");
        Tri("wizard.min_stay_note", "Bu tarihlerde en az {0} gece", "Minimum {0} nights for these dates", "الحد الأدنى {0} ليالٍ لهذه التواريخ", "wizard");
        Tri("wizard.max_stay_note", "Bu tarihlerde en fazla {0} gece", "Maximum {0} nights for these dates", "الحد الأقصى {0} ليالٍ لهذه التواريخ", "wizard");
        Tri("wizard.closed_arrival_note", "Bu tarihte giriş yapılamıyor", "No check-in on this date", "لا يمكن تسجيل الوصول في هذا التاريخ", "wizard");
        Tri("wizard.closed_departure_note", "Bu tarihte çıkış yapılamıyor", "No check-out on this date", "لا يمكن المغادرة في هذا التاريخ", "wizard");
        Tri("rateplan.label", "Fiyat seçeneği", "Rate option", "خيار السعر", "rateplan");
        Tri("reservation.identity_number", "Kimlik numarası", "ID number", "رقم الهوية", "reservation");
        Tri("reservation.identity_tc", "T.C. vatandaşıyım (T.C. kimlik no)", "Turkish citizen (T.R. ID number)", "مواطن تركي (رقم الهوية التركية)", "reservation");
        Tri("reservation.identity_passport", "Pasaport no", "Passport number", "رقم جواز السفر", "reservation");
        Tri("reservation.identity_tc_placeholder", "11 haneli T.C. kimlik numaranız", "Your 11-digit T.R. ID number", "رقم الهوية التركية المكوّن من 11 رقمًا", "reservation");
        Tri("reservation.identity_passport_placeholder", "Pasaport numaranız", "Your passport number", "رقم جواز سفرك", "reservation");
        Tri("reservation.identity_help", "İsteğe bağlı — konaklama kaydınızı (kimlik bildirimi) hızlandırır. Şifreli saklanır.", "Optional — speeds up your registration at check-in (identity notification). Stored encrypted.", "اختياري — يسرّع تسجيلكم عند الوصول (إشعار الهوية). يُحفظ مشفّرًا.", "reservation");
        Tri("reservation.identity_help_required", "Konaklama kaydı (kimlik bildirimi) için gereklidir. Şifreli saklanır.", "Required for registration at check-in (identity notification). Stored encrypted.", "مطلوب لتسجيلكم عند الوصول (إشعار الهوية). يُحفظ مشفّرًا.", "reservation");
        Tri("validation.identity_required", "Kimlik numaranızı girin.", "Please enter your ID number.", "يرجى إدخال رقم الهوية.", "validation");
        Tri("validation.tc_invalid", "Geçerli bir T.C. kimlik numarası girin (11 hane).", "Please enter a valid T.R. ID number (11 digits).", "يرجى إدخال رقم هوية تركية صالح (11 رقمًا).", "validation");
        Tri("validation.passport_invalid", "Geçerli bir pasaport numarası girin (harf ve rakam, en az 5 karakter).", "Please enter a valid passport number (letters and digits, at least 5 characters).", "يرجى إدخال رقم جواز سفر صالح (أحرف وأرقام، 5 أحرف على الأقل).", "validation");
        Tri("legal.only_turkish_note",
            "Bu metnin bu dildeki karşılığı henüz girilmemiştir; aşağıdaki Türkçe metin geçerlidir.",
            "This document is not available in your language yet; the Turkish text below applies. Sözleşmeler Türk hukukuna tabidir ve Türkçe metin esastır.",
            "هذا المستند غير متوفر بلغتك بعد؛ النص التركي أدناه هو الساري. العقود تخضع للقانون التركي والنص التركي هو الأساس.",
            "legal");
        Tri("reservation.night_unit", "gece", "nights", "ليالٍ", "reservation");
        Tri("reservation.terms_accept", "Aşağıdaki metinleri okudum ve kabul ediyorum:",
            "I have read and accept the following:", "لقد قرأت ما يلي وأوافق عليه:", "reservation");
        Tri("reservation.terms_accept_nolinks", "Rezervasyon, iptal ve ön ödeme koşullarını okudum ve kabul ediyorum.",
            "I have read and accept the booking, cancellation and prepayment terms.",
            "لقد قرأت شروط الحجز والإلغاء والدفع المسبق وأوافق عليها.", "reservation");
        Tri("reservation.terms_required", "Devam etmek için koşulları onaylamanız gerekiyor.",
            "Please accept the terms to continue.", "يرجى الموافقة على الشروط للمتابعة.", "reservation");
        Tri("reservation.terms_accepted", "Koşullar onaylandı", "Terms accepted", "تمت الموافقة على الشروط", "reservation");
        Tri("reservation.err.room_not_found", "Seçilen oda bulunamadı.", "The selected room could not be found.", "لم يتم العثور على الغرفة المختارة.", "reservation");
        Tri("reservation.err.room_inactive", "Seçilen oda şu anda rezervasyona kapalı.", "The selected room is currently not available for booking.", "الغرفة المختارة غير متاحة للحجز حالياً.", "reservation");
        Tri("reservation.err.past_checkin", "Giriş tarihi bugünden önce olamaz.", "The check-in date cannot be in the past.", "لا يمكن أن يكون تاريخ الوصول في الماضي.", "reservation");
        Tri("reservation.err.checkout_order", "Çıkış tarihi giriş tarihinden sonra olmalıdır.", "The check-out date must be after the check-in date.", "يجب أن يكون تاريخ المغادرة بعد تاريخ الوصول.", "reservation");
        Tri("reservation.err.min_guest", "Her odada en az 1 kişi olmalıdır.", "Each room must have at least 1 guest.", "يجب أن يكون في كل غرفة ضيف واحد على الأقل.", "reservation");
        Tri("reservation.err.capacity", "{0} en fazla {1} kişiliktir.", "{0} accommodates at most {1} guests.", "تتسع {0} لـ {1} أشخاص كحد أقصى.", "reservation");
        Tri("reservation.err.children_none", "{0} odasına ücretsiz çocuk eklenemez.", "Free children cannot be added to {0}.", "لا يمكن إضافة أطفال مجاناً إلى {0}.", "reservation");
        Tri("reservation.err.children_max", "{0} odasına en fazla {1} ücretsiz çocuk eklenebilir.", "At most {1} free children can be added to {0}.", "يمكن إضافة {1} أطفال مجاناً كحد أقصى إلى {0}.", "reservation");
        Tri("reservation.err.unavailable", "Seçilen tarihler için {0} müsait değil.", "{0} is not available for the selected dates.", "{0} غير متاحة في التواريخ المختارة.", "reservation");
        Tri("reservation.err.extra_unavailable", "\"{0}\" hizmeti {1} için artık sunulmuyor. Lütfen seçiminizi kontrol edin.", "The service \"{0}\" is no longer offered for {1}. Please review your selection.", "لم تعد خدمة \"{0}\" متاحة لـ {1}. يرجى مراجعة اختيارك.", "reservation");
        Tri("reservation.err.price_changed", "Fiyat değişti. Güncel toplam: {0}. Lütfen yeni fiyatı kontrol edip tekrar onaylayın.", "The price has changed. New total: {0}. Please review the new price and confirm again.", "تغيّر السعر. الإجمالي الجديد: {0}. يرجى مراجعة السعر الجديد والتأكيد مرة أخرى.", "reservation");
        Tri("reservation.err.busy", "Şu anda yoğunluk var; lütfen birkaç saniye sonra tekrar deneyin.", "The system is busy right now; please try again in a few seconds.", "النظام مشغول حالياً؛ يرجى المحاولة بعد بضع ثوانٍ.", "reservation");
        Tri("reservation.err.duplicate_room","Aynı oda birden fazla seçilemez.", "The same room cannot be selected more than once.", "لا يمكن اختيار الغرفة نفسها أكثر من مرة.", "reservation");
        Tri("reservation.err.too_many_rooms", "Tek rezervasyonda en fazla {0} oda seçilebilir.", "At most {0} rooms can be booked at once.", "يمكن حجز {0} غرف كحد أقصى في حجز واحد.", "reservation");
        Tri("reservation.err.card_unavailable", "Kartla online ödeme şu anda kullanılamıyor. Lütfen başka bir ödeme yöntemi seçin.", "Online card payment is currently unavailable. Please choose another payment method.", "الدفع الإلكتروني بالبطاقة غير متاح حالياً. يرجى اختيار طريقة دفع أخرى.", "reservation");
        Tri("validation.max_length", "En fazla {0} karakter girilebilir.", "At most {0} characters are allowed.", "يُسمح بـ {0} حرفاً كحد أقصى.", "validation");
        Tri("validation.invalid_value", "Geçersiz değer.", "Invalid value.", "قيمة غير صالحة.", "validation");
        Tri("validation.payment_method_invalid", "Lütfen geçerli bir ödeme yöntemi seçin.", "Please choose a valid payment method.", "يرجى اختيار طريقة دفع صالحة.", "validation");
        Tri("reservation.err.terms_changed", "Koşul metinleri siz formu doldururken güncellendi. Lütfen bağlantılardan güncel metni inceleyip onay kutusunu yeniden işaretleyin.", "The terms were updated while you were filling in the form. Please review the current texts via the links and tick the box again.", "تم تحديث الشروط أثناء تعبئة النموذج. يرجى مراجعة النصوص الحالية عبر الروابط ووضع علامة في المربع مرة أخرى.", "reservation");
        Tri("reservation.js_too_many_requests", "Çok fazla deneme yapıldı. Lütfen bir dakika bekleyip tekrar deneyin.", "Too many attempts. Please wait a minute and try again.", "محاولات كثيرة جداً. يرجى الانتظار دقيقة ثم المحاولة مرة أخرى.", "reservation");
        Tri("reservation.js_network_error", "Bağlantı kesildi. Tekrar gönderebilirsiniz; aynı rezervasyon iki kez oluşturulmaz.", "The connection was lost. You can submit again; the same booking will not be created twice.", "انقطع الاتصال. يمكنك الإرسال مرة أخرى؛ لن يتم إنشاء الحجز نفسه مرتين.", "reservation");
        Tri("reservation.js_price_updating", "Fiyat güncelleniyor…", "Updating price…", "جارٍ تحديث السعر…", "reservation");
        Tri("reservation.js_room_no_longer_available", "Seçtiğiniz oda bu tarihler için artık müsait değil. Lütfen başka bir seçenek seçin.", "The room you selected is no longer available for these dates. Please choose another option.", "الغرفة التي اخترتها لم تعد متاحة في هذه التواريخ. يرجى اختيار خيار آخر.", "reservation");
        Tri("reservation.js_confirm_new_price", "Yeni fiyatı gördüm, onaylıyorum", "I have seen the new price and confirm it", "اطّلعت على السعر الجديد وأؤكده", "reservation");
        Tri("reservation.err.group_capacity", "Seçilen odalar bu kişi sayısını karşılamıyor (her odada en az 1 yetişkin; kapasite ve çocuk limiti aşılamaz).", "The selected rooms cannot accommodate this number of guests (at least 1 adult per room; capacity and child limits apply).", "الغرف المختارة لا تستوعب هذا العدد من الضيوف (بالغ واحد على الأقل في كل غرفة؛ مع مراعاة السعة وحد الأطفال).", "reservation");
        Tri("wizard.skip_to_content", "İçeriğe geç", "Skip to content", "انتقل إلى المحتوى", "wizard");
        Tri("wizard.back_to_site", "Siteye dön", "Back to site", "العودة إلى الموقع", "wizard");
        Tri("wizard.support", "Destek", "Support", "الدعم", "wizard");
        Tri("wizard.online_booking", "Online Rezervasyon", "Online Booking", "الحجز عبر الإنترنت", "wizard");
        Tri("wizard.language", "Dil", "Language", "اللغة", "wizard");
        Tri("wizard.progress_label", "Rezervasyon adımları", "Booking steps", "خطوات الحجز", "wizard");
        Tri("wizard.step_dates", "Tarih ve Misafir", "Dates & Guests", "التواريخ والضيوف", "wizard");
        Tri("wizard.step_rooms", "Oda Seçimi", "Room Selection", "اختيار الغرفة", "wizard");
        Tri("wizard.step_extras", "Ek Hizmetler", "Extras", "الخدمات الإضافية", "wizard");
        Tri("wizard.step_guest", "Misafir Bilgileri", "Guest Details", "بيانات الضيف", "wizard");
        Tri("wizard.step_payment", "Ödeme ve Onay", "Payment & Confirmation", "الدفع والتأكيد", "wizard");
        Tri("wizard.step_current", "(geçerli adım)", "(current step)", "(الخطوة الحالية)", "wizard");
        Tri("wizard.step_done", "(tamamlandı)", "(completed)", "(مكتملة)", "wizard");
        Tri("wizard.step_locked", "(henüz erişilemez)", "(not available yet)", "(غير متاحة بعد)", "wizard");
        Tri("wizard.night", "gece", "night", "ليلة", "wizard");
        Tri("wizard.nights", "gece", "nights", "ليالٍ", "wizard");
        Tri("wizard.adult", "yetişkin", "adult", "بالغ", "wizard");
        Tri("wizard.adults", "Yetişkin", "Adults", "البالغون", "wizard");
        Tri("wizard.child", "çocuk", "child", "طفل", "wizard");
        Tri("wizard.children_short", "çocuk", "children", "أطفال", "wizard");
        Tri("wizard.children", "Çocuk", "Children", "الأطفال", "wizard");
        Tri("wizard.adults_hint", "{0} yaş ve üzeri", "Age {0} and over", "من عمر {0} سنوات فأكثر", "wizard");
        Tri("wizard.children_hint", "{0} yaş ve altı, ücretsiz", "Age {0} and under, free of charge", "بعمر {0} سنوات وأقل، مجانًا", "wizard");
        Tri("wizard.adults_decrease", "Yetişkin sayısını azalt", "Decrease adults", "تقليل عدد البالغين", "wizard");
        Tri("wizard.adults_increase", "Yetişkin sayısını artır", "Increase adults", "زيادة عدد البالغين", "wizard");
        Tri("wizard.children_decrease", "Çocuk sayısını azalt", "Decrease children", "تقليل عدد الأطفال", "wizard");
        Tri("wizard.children_increase", "Çocuk sayısını artır", "Increase children", "زيادة عدد الأطفال", "wizard");
        Tri("wizard.guest_limit_note", "Tek rezervasyonda en fazla {0} yetişkin.", "Up to {0} adults per booking.", "بحد أقصى {0} بالغين في الحجز الواحد.", "wizard");
        Tri("wizard.nights_summary", "{0} gece · {1} – {2}", "{0} night(s) · {1} – {2}", "{0} ليلة · {1} – {2}", "wizard");
        Tri("wizard.pick_dates", "Lütfen giriş ve çıkış tarihlerini seçin.", "Please choose check-in and check-out dates.", "يرجى اختيار تاريخي الوصول والمغادرة.", "wizard");
        Tri("wizard.invalid_range", "Çıkış tarihi girişten sonra olmalı; giriş bugünden önce olamaz.", "Check-out must be after check-in, and check-in cannot be in the past.", "يجب أن يكون تاريخ المغادرة بعد الوصول، ولا يمكن أن يكون الوصول في الماضي.", "wizard");
        Tri("wizard.search_button", "Müsait Odaları Ara", "Search Available Rooms", "ابحث عن الغرف المتاحة", "wizard");
        Tri("wizard.searching", "Müsait odalar aranıyor…", "Searching available rooms…", "جارٍ البحث عن الغرف المتاحة…", "wizard");
        Tri("wizard.search_error", "Müsait odalar alınamadı.", "Available rooms could not be loaded.", "تعذر تحميل الغرف المتاحة.", "wizard");
        Tri("wizard.no_results", "Seçtiğiniz tarih ve kişi sayısı için müsait oda bulunamadı. Tarihleri değiştirmeyi ya da takvimden boş günlere bakmayı deneyin.", "No rooms are available for the selected dates and guests. Try other dates or check the calendar for free nights.", "لا توجد غرف متاحة للتواريخ وعدد الضيوف المحددين. جرّب تواريخ أخرى أو راجع التقويم للّيالي المتاحة.", "wizard");
        Tri("wizard.retry", "Tekrar dene", "Try again", "حاول مرة أخرى", "wizard");
        Tri("wizard.calendar_title", "Müsaitlik ve fiyat takvimi", "Availability & price calendar", "تقويم التوفر والأسعار", "wizard");
        Tri("wizard.calendar_intro", "Oda bazında gecelik durum ve fiyat. Giriş gecesini, ardından son geceyi seçin. Kesin müsaitlik, aramada seçtiğiniz tarihlerin tamamı için yeniden kontrol edilir.", "Nightly status and price per room. Pick the first night, then the last night. Exact availability is re-checked for your whole stay when you search.", "الحالة والسعر لكل ليلة ولكل غرفة. اختر الليلة الأولى ثم الليلة الأخيرة. يُعاد التحقق من التوفر الدقيق لكامل الإقامة عند البحث.", "wizard");
        Tri("wizard.calendar_prev", "Önceki günler", "Previous days", "الأيام السابقة", "wizard");
        Tri("wizard.calendar_next", "Sonraki günler", "Next days", "الأيام التالية", "wizard");
        Tri("wizard.legend", "Renk açıklaması", "Legend", "دليل الألوان", "wizard");
        Tri("wizard.status_available", "Müsait", "Available", "متاح", "wizard");
        Tri("wizard.status_booked", "Dolu", "Booked", "محجوز", "wizard");
        Tri("wizard.status_closed", "Satışa kapalı", "Closed", "مغلق للحجز", "wizard");
        Tri("wizard.grid_price_for", "Fiyatlar {0} yetişkin için gecelik tutardır.", "Prices are per night for {0} adult(s).", "الأسعار لليلة الواحدة لعدد {0} من البالغين.", "wizard");
        Tri("wizard.grid_price_cap", "{0} kişilik fiyat (oda kapasitesi)", "Price for {0} (room capacity)", "سعر {0} أشخاص (سعة الغرفة)", "wizard");
        Tri("wizard.grid_pick_last_night", "Giriş: {0}. Şimdi son gecenizi seçin.", "Check-in: {0}. Now choose your last night.", "الوصول: {0}. اختر الآن ليلتك الأخيرة.", "wizard");
        Tri("wizard.grid_range_ok", "Bu aralıkta boş", "Free for these nights", "متاحة لهذه الليالي", "wizard");
        Tri("wizard.grid_range_partial", "Aralıkta dolu/kapalı gece var", "Some nights are taken", "بعض الليالي غير متاحة", "wizard");
        Tri("wizard.grid_error", "Takvim yüklenemedi.", "The calendar could not be loaded.", "تعذر تحميل التقويم.", "wizard");
        Tri("wizard.result_count", "{0} oda", "{0} room(s)", "{0} غرفة", "wizard");
        Tri("wizard.single_tab", "Tek oda ({0})", "Single room ({0})", "غرفة واحدة ({0})", "wizard");
        Tri("wizard.multi_tab", "Birden fazla oda ({0})", "Multiple rooms ({0})", "أكثر من غرفة ({0})", "wizard");
        Tri("wizard.multi_only", "Bu kişi sayısı tek odaya sığmıyor; aşağıdaki oda birleşimlerinden birini seçebilirsiniz.", "This group does not fit in a single room; you can choose one of the room combinations below.", "هذه المجموعة لا تتسع في غرفة واحدة؛ يمكنك اختيار إحدى مجموعات الغرف أدناه.", "wizard");
        Tri("wizard.sort", "Sırala", "Sort", "ترتيب", "wizard");
        Tri("wizard.sort_recommended", "Önerilen", "Recommended", "المقترح", "wizard");
        Tri("wizard.sort_price_asc", "Fiyat (artan)", "Price (low to high)", "السعر (من الأقل)", "wizard");
        Tri("wizard.sort_price_desc", "Fiyat (azalan)", "Price (high to low)", "السعر (من الأعلى)", "wizard");
        Tri("wizard.sort_name", "Ad (A–Z)", "Name (A–Z)", "الاسم (أ–ي)", "wizard");
        Tri("wizard.layout", "Görünüm", "Layout", "طريقة العرض", "wizard");
        Tri("wizard.layout_list", "Liste görünümü", "List view", "عرض القائمة", "wizard");
        Tri("wizard.layout_grid", "Izgara görünümü", "Grid view", "عرض الشبكة", "wizard");
        Tri("wizard.filters", "Özellikler", "Features", "الميزات", "wizard");
        Tri("wizard.filters_none_match", "Seçili özelliklerin hepsine sahip oda yok.", "No room has all of the selected features.", "لا توجد غرفة تتوفر فيها كل الميزات المحددة.", "wizard");
        Tri("wizard.clear_filters", "Filtreleri temizle", "Clear filters", "مسح عوامل التصفية", "wizard");
        Tri("wizard.max_guests", "En fazla {0} kişi", "Up to {0} guests", "حتى {0} أشخاص", "wizard");
        Tri("wizard.capacity", "Kapasite", "Capacity", "السعة", "wizard");
        Tri("wizard.sqm", "{0} m²", "{0} m²", "{0} م²", "wizard");
        Tri("wizard.bed", "Yatak", "Beds", "الأسرّة", "wizard");
        Tri("wizard.view", "Manzara", "View", "الإطلالة", "wizard");
        Tri("wizard.pets_allowed", "Evcil hayvan kabul edilir", "Pets allowed", "يُسمح بالحيوانات الأليفة", "wizard");
        Tri("wizard.pets_not_allowed", "Evcil hayvan kabul edilmez", "No pets", "لا يُسمح بالحيوانات الأليفة", "wizard");
        Tri("wizard.smoking_allowed", "Sigara içilebilir", "Smoking allowed", "يُسمح بالتدخين", "wizard");
        Tri("wizard.smoking_not_allowed", "Sigara içilmez", "Non-smoking", "ممنوع التدخين", "wizard");
        Tri("wizard.breakfast_included", "Kahvaltı dahil", "Breakfast included", "الإفطار مشمول", "wizard");
        Tri("wizard.taxes_included", "Vergiler dahil", "Taxes included", "الضرائب مشمولة", "wizard");
        Tri("wizard.total_for", "{0} gece toplam", "total for {0} night(s)", "الإجمالي لـ {0} ليلة", "wizard");
        Tri("wizard.avg_nightly", "Gecelik ortalama {0}", "Average per night {0}", "متوسط الليلة {0}", "wizard");
        Tri("wizard.select_room", "Odayı seç", "Select room", "اختر الغرفة", "wizard");
        Tri("wizard.select_rooms", "Bu odaları seç", "Select these rooms", "اختر هذه الغرف", "wizard");
        Tri("wizard.selected", "Seçildi", "Selected", "تم الاختيار", "wizard");
        Tri("wizard.room_details", "Oda ayrıntıları", "Room details", "تفاصيل الغرفة", "wizard");
        Tri("wizard.more_amenities", "+{0} daha", "+{0} more", "+{0} أخرى", "wizard");
        Tri("wizard.photos", "{0} fotoğraf", "{0} photos", "{0} صور", "wizard");
        Tri("wizard.preselected_note", "İncelediğiniz oda bu tarihlerde müsait ve seçildi. Dilerseniz başka bir oda seçebilirsiniz.", "The room you were viewing is available for these dates and has been selected. You can choose another room if you like.", "الغرفة التي كنت تتصفحها متاحة في هذه التواريخ وتم اختيارها. يمكنك اختيار غرفة أخرى إن شئت.", "wizard");
        Tri("wizard.preselected_unavailable", "İncelediğiniz oda bu tarihlerde müsait değil; diğer seçenekler aşağıda.", "The room you were viewing is not available for these dates; other options are listed below.", "الغرفة التي كنت تتصفحها غير متاحة في هذه التواريخ؛ الخيارات الأخرى أدناه.", "wizard");
        Tri("wizard.combo_rooms", "{0} odalı konaklama", "Stay in {0} rooms", "إقامة في {0} غرف", "wizard");
        Tri("wizard.combo_occupancy", "Kişi dağılımı", "Guest distribution", "توزيع الضيوف", "wizard");
        Tri("wizard.checkin_time", "Giriş {0}", "Check-in {0}", "الوصول {0}", "wizard");
        Tri("wizard.checkout_time", "Çıkış {0}", "Check-out {0}", "المغادرة {0}", "wizard");
        Tri("wizard.extras_intro", "İsteğe bağlı hizmetleri ekleyebilirsiniz. Tutarlar özet bölümünde sunucu tarafından hesaplanır.", "You can add optional services. Amounts are calculated by the hotel system in the summary.", "يمكنك إضافة خدمات اختيارية. تُحسب المبالغ في الملخص من نظام الفندق.", "wizard");
        Tri("wizard.extras_for", "{0} için hizmetler", "Services for {0}", "الخدمات لـ {0}", "wizard");
        Tri("payment.pay_at_hotel_label", "Otelde Ödeme", "Pay at the Hotel", "الدفع في الفندق", "payment");
        Tri("confirmation.pending_note_pay_at_hotel", "Rezervasyonunuz otelin onayına iletildi. Ödemenizi girişte otelde yapabilirsiniz.", "Your reservation has been sent to the hotel for approval. You can pay at the hotel on arrival.", "تم إرسال حجزكم إلى الفندق للموافقة. يمكنكم الدفع في الفندق عند الوصول.", "confirmation");
        Tri("wizard.pay_at_hotel_info", "Şimdi ödeme yapmazsınız; ödemenizi girişte otelde yaparsınız.", "You pay nothing now; you pay at the hotel on arrival.", "لن تدفعوا الآن؛ تدفعون في الفندق عند الوصول.", "wizard");
        Tri("wizard.split_rooms_note", "Bu kişi sayısı tek odaya sığmıyor; birden fazla oda seçip misafirleri odalara dağıtabilirsiniz.", "This group does not fit in a single room; select several rooms and share the guests between them.", "هذه المجموعة لا تتسع في غرفة واحدة؛ اختاروا عدة غرف ووزعوا الضيوف عليها.", "wizard");
        Tri("wizard.remove_room","Odayı çıkar", "Remove room", "إزالة الغرفة", "wizard");
        Tri("wizard.need_more_rooms", "Seçilen odalar {0} yetişkin ve {1} çocuk için yetmiyor; başka oda ekleyin.", "The selected rooms do not fit {0} adults and {1} children; add another room.", "الغرف المختارة لا تكفي {0} بالغين و{1} أطفال؛ أضيفوا غرفة أخرى.", "wizard");
        Tri("wizard.occupancy_mismatch", "Odalardaki kişi sayısı toplamı {0} yetişkin ve {1} çocuk olmalı.", "The rooms must add up to {0} adults and {1} children.", "يجب أن يكون مجموع الغرف {0} بالغين و{1} أطفال.", "wizard");
        Tri("wizard.no_more_adults", "Her odada en az bir yetişkin olmalı; yetişkin sayısından çok oda seçilemez.", "Each room needs at least one adult; you cannot select more rooms than adults.", "تحتاج كل غرفة إلى بالغ واحد على الأقل؛ لا يمكن اختيار غرف أكثر من عدد البالغين.", "wizard");
        Tri("wizard.too_many_rooms", "Bir rezervasyonda en fazla {0} oda seçilebilir.", "You can select at most {0} rooms in one reservation.", "يمكن اختيار {0} غرف كحد أقصى في حجز واحد.", "wizard");
        Tri("wizard.room_adults", "Yetişkin", "Adults", "البالغون", "wizard");
        Tri("wizard.room_children", "Çocuk", "Children", "الأطفال", "wizard");
        Tri("wizard.nightly_title", "Günlük fiyat", "Nightly prices", "السعر اليومي", "wizard");
        Tri("wizard.filter_plan", "Fiyat seçeneği", "Rate option", "خيار السعر", "wizard");
        Tri("wizard.filter_plan_all", "Tümü", "All", "الكل", "wizard");
        Tri("wizard.filter_budget", "Bütçe (toplam)", "Budget (total)", "الميزانية (الإجمالي)", "wizard");
        Tri("wizard.filter_budget_any", "Sınırsız", "No limit", "بلا حد", "wizard");
        Tri("wizard.partial_room_note", "Bu oda {0} kişiliktir; diğer misafirler için başka oda ekleyin.", "This room sleeps {0}; add another room for the other guests.", "تتسع هذه الغرفة لـ {0} أشخاص؛ أضيفوا غرفة أخرى لبقية الضيوف.", "wizard");
        Tri("wizard.no_extras","Bu konaklama için sunulan ek hizmet yok.", "No extra services are offered for this stay.", "لا توجد خدمات إضافية لهذه الإقامة.", "wizard");
        Tri("wizard.skip_extras", "Hizmet eklemeden devam et", "Continue without extras", "المتابعة دون خدمات إضافية", "wizard");
        Tri("wizard.scope_person_night", "kişi başı / gece", "per person / night", "لكل شخص / ليلة", "wizard");
        // Ek hizmet hesabı yalnız yetişkin sayar; seed var olan anahtarı güncellemediği için yeni anahtar (eskisi artık kullanılmıyor).
        Tri("wizard.scope_adult_night", "yetişkin başı / gece", "per adult / night", "لكل بالغ / ليلة", "wizard");
        Tri("wizard.scope_fixed_room", "sabit ücret · bu oda için bir kez", "fixed fee · once for this room", "رسوم ثابتة · مرة واحدة لهذه الغرفة", "wizard");
        Tri("wizard.extra_unavailable", "Seçtiğiniz bir ek hizmet artık sunulmuyor ve seçiminizden çıkarıldı. {0}", "One of your selected extras is no longer offered and was removed. {0}", "لم تعد إحدى الخدمات الإضافية المختارة متاحة وتمت إزالتها. {0}", "wizard");
        Tri("wizard.extra_price_changed", "Ek hizmet fiyatı güncellendi: {0}. Toplam yeniden hesaplandı.", "Extra service price updated: {0}. The total has been recalculated.", "تم تحديث سعر الخدمة الإضافية: {0}. أُعيد حساب الإجمالي.", "wizard");
        Tri("wizard.price_on_select", "Oda seçildiğinde hesaplanır", "Calculated once you choose a room", "يُحسب عند اختيار الغرفة", "wizard");
        Tri("wizard.price_failed", "Fiyat alınamadı.", "The price could not be loaded.", "تعذر تحميل السعر.", "wizard");
        Tri("wizard.price_changed", "Fiyat değişti. Lütfen yeni toplamı kontrol edip onaylayın.", "The price has changed. Please check and confirm the new total.", "تغيّر السعر. يرجى مراجعة الإجمالي الجديد وتأكيده.", "wizard");
        Tri("wizard.optional", "isteğe bağlı", "optional", "اختياري", "wizard");
        Tri("wizard.back", "Geri", "Back", "رجوع", "wizard");
        Tri("wizard.payment_required", "Lütfen bir ödeme yöntemi seçin.", "Please choose a payment method.", "يرجى اختيار طريقة الدفع.", "wizard");
        Tri("wizard.card_info", "Rezervasyon oluşturulduktan sonra kart ödemesi için ödeme sağlayıcısının ödeme sayfasına yönlendirilirsiniz. Kart bilgileriniz bu formda istenmez.", "After the booking is created you will be taken to the payment provider's page to pay by card. Card details are not requested on this form.", "بعد إنشاء الحجز سيتم توجيهك إلى صفحة مزوّد الدفع للدفع بالبطاقة. لا تُطلب بيانات البطاقة في هذا النموذج.", "wizard");
        Tri("wizard.bank_info", "Ödeme bilgileri ve süre, rezervasyon talebiniz alındıktan sonra onay sayfasında da gösterilir.", "Payment details and the deadline are also shown on the confirmation page after your request is received.", "تظهر تفاصيل الدفع والمهلة أيضًا في صفحة التأكيد بعد استلام طلبك.", "wizard");
        Tri("wizard.review_title", "Rezervasyonunuzu kontrol edin", "Review your booking", "راجع حجزك", "wizard");
        Tri("wizard.pending_note", "Gönderdiğinizde rezervasyon talebiniz oluşturulur ve onay/ödeme adımları onay sayfasında açıklanır.", "When you submit, your booking request is created; the confirmation and payment steps are explained on the next page.", "عند الإرسال يتم إنشاء طلب الحجز، وتُشرح خطوات التأكيد والدفع في الصفحة التالية.", "wizard");
        Tri("wizard.submit_request", "Rezervasyon talebini gönder", "Send booking request", "إرسال طلب الحجز", "wizard");
        Tri("wizard.submit_card", "Rezervasyonu oluştur ve ödemeye geç", "Create booking and continue to payment", "إنشاء الحجز والمتابعة إلى الدفع", "wizard");
        Tri("wizard.retry_submit", "Tekrar gönder", "Send again", "إرسال مرة أخرى", "wizard");
        Tri("wizard.open_in_new_tab", "Yeni sekmede aç", "Open in new tab", "فتح في علامة تبويب جديدة", "wizard");
        Tri("wizard.close", "Kapat", "Close", "إغلاق", "wizard");
        Tri("wizard.loading", "Yükleniyor…", "Loading…", "جارٍ التحميل…", "wizard");
        Tri("wizard.guests", "Misafirler", "Guests", "الضيوف", "wizard");
        Tri("wizard.rooms", "Odalar", "Rooms", "الغرف", "wizard");
        Tri("wizard.dates", "Tarihler", "Dates", "التواريخ", "wizard");
        Tri("wizard.selection_cleared", "Tarih veya kişi sayısı değişti; oda seçimi ve fiyat temizlendi.", "Dates or guests changed; the room selection and price were cleared.", "تغيّرت التواريخ أو عدد الضيوف؛ تم مسح اختيار الغرفة والسعر.", "wizard");

        // 15.11.2026 misafir akışı: adım düğmeleri sonraki adımı söyler; hizmet kartında bu konaklamaya eklenen tutar;
        // oda detayında seçilen tarihlerin toplamı ve tarih seçilmeden genel iptal kuralı (somut tarihsiz).
        Tri("wizard.next_extras", "Ek hizmetlere geç", "Continue to extras", "المتابعة إلى الخدمات الإضافية", "wizard");
        Tri("wizard.next_guest", "Misafir bilgilerine geç", "Continue to guest details", "المتابعة إلى بيانات الضيف", "wizard");
        Tri("wizard.next_payment", "Ödeme ve onaya geç", "Continue to payment & confirmation", "المتابعة إلى الدفع والتأكيد", "wizard");
        Tri("wizard.continue_without_extras", "Ek hizmet almadan devam et", "Continue without extras", "المتابعة دون خدمات إضافية", "wizard");
        Tri("wizard.stay_amount", "Bu konaklama için {0}", "{0} for this stay", "{0} لهذه الإقامة", "wizard");
        Tri("wizard.rooms_count", "{0} oda", "{0} rooms", "{0} غرف", "wizard");
        Tri("rooms.stay_total", "{0} yetişkin için toplam {1}", "Total for {0} adult(s): {1}", "الإجمالي لـ {0} بالغين: {1}", "rooms");
        // Oda penceresi: pencereden seçim, galeri denetimleri, seçilen konaklama (15.11.2026).
        Tri("wizard.select_this_room", "Bu odayı seç", "Select this room", "اختر هذه الغرفة", "wizard");
        Tri("wizard.dialog_stay", "Seçilen konaklama", "Your stay", "إقامتك", "wizard");
        Tri("wizard.gallery_prev", "Önceki fotoğraf", "Previous photo", "الصورة السابقة", "wizard");
        Tri("wizard.gallery_next", "Sonraki fotoğraf", "Next photo", "الصورة التالية", "wizard");
        Tri("wizard.gallery_label", "{0} fotoğrafları", "Photos of {0}", "صور {0}", "wizard");
        Tri("wizard.photo_position", "Fotoğraf {0} / {1}", "Photo {0} of {1}", "الصورة {0} من {1}", "wizard");
        Tri("wizard.cancellation_title", "İptal koşulu", "Cancellation terms", "شروط الإلغاء", "wizard");
        Tri("wizard.room_added", "{0} seçildi.", "{0} selected.", "تم اختيار {0}.", "wizard");
        Tri("wizard.room_removed", "{0} seçimden çıkarıldı.", "{0} removed from your selection.", "تمت إزالة {0} من اختيارك.", "wizard");
        Tri("policy.free_days_before", "Girişten {0} gün öncesine kadar ücretsiz iptal.", "Free cancellation until {0} days before check-in.", "إلغاء مجاني حتى {0} يوماً قبل الوصول.", "policy");

        // Tasarım T2c: misafir e-postasındaki takip bağlantısı (Heritage'da yalnız koddaki yedek metin vardı).
        Tri("email.track_button", "Rezervasyonumu Takip Et", "Track My Reservation", "تتبع حجزي", "email");

        // W-02: kişi sayısının çoğulu (1 → rooms.person, 1'den fazla → rooms.persons; bkz. GuestCountLabel).
        Tri("rooms.persons", "kişi", "people", "أشخاص", "rooms");

        // W-03: misafir e-postasındaki bilgi satırı otelin ayarlarından (sabit 14:00/12:00/48 saat yerine).
        Tri("email.stay_times", "Giriş saati {0}, çıkış saati {1}.", "Check-in from {0}, check-out by {1}.", "تسجيل الوصول من {0}، والمغادرة حتى {1}.", "email");
        Tri("email.free_cancellation_until", "Ücretsiz iptal: {0} tarihine kadar.", "Free cancellation until {0}.", "إلغاء مجاني حتى {0}.", "email");

        // ── ODA SAYFASI: tek rezervasyon kutusu ve ortak galeri (docs/GUEST_ROOM_CARDS.md §6) ──────────
        Tri("rooms.go_to_booking", "Rezervasyona geç", "Continue to booking", "متابعة الحجز", "rooms");
        Tri("rooms.booking_box", "Rezervasyon", "Booking", "الحجز", "rooms");
        Tri("rooms.stay_total_children", "{0} yetişkin + {1} çocuk için toplam {2}", "Total for {0} adult(s) + {1} child(ren): {2}", "الإجمالي لـ {0} بالغين و{1} أطفال: {2}", "rooms");
        Tri("rooms.house_rules", "Ev kuralları", "House rules", "قواعد الإقامة", "rooms");
        Tri("rooms.location", "Konum", "Location", "الموقع", "rooms");
        Tri("common.breadcrumb", "Sayfa konumu", "Breadcrumb", "مسار التنقل", "common");
        Tri("gallery.open_fullscreen", "Fotoğrafı tam ekran aç", "Open photo full screen", "فتح الصورة بملء الشاشة", "gallery");
        Tri("gallery.close", "Tam ekranı kapat", "Close full screen", "إغلاق ملء الشاشة", "gallery");
        Tri("gallery.viewer_label", "{0} fotoğrafları — tam ekran", "Photos of {0} — full screen", "صور {0} — ملء الشاشة", "gallery");

        // ── İLETİŞİM VE HAKKIMIZDA SAYFALARI (docs/GUEST_CONTACT_ABOUT.md) — metinler GuestInfoText'ten (yedek metinle tek kaynak) ──
        foreach (var (key, text) in IVA.HotelManagement.Core.Helpers.GuestInfoText.Defaults)
            Tri(key, text.Tr, text.En, text.Ar, key[..key.IndexOf('.')]);

        // ── İŞLETME TÜRÜNE GÖRE KATALOG BAŞLIĞI VE BİRİM (docs/GUEST_ROOM_CARDS.md §4) ──────────
        // rooms.title.{tür} / rooms.unit.{tür}; metinler LodgingUnitText.Defaults'tan (yedek metinle tek kaynak).
        foreach (var slug in IVA.HotelManagement.Core.Helpers.LodgingUnitText.Slugs)
        {
            var d = IVA.HotelManagement.Core.Helpers.LodgingUnitText.Defaults;
            Tri(IVA.HotelManagement.Core.Helpers.LodgingUnitText.TitleKey(slug), d["tr"][slug].Title, d["en"][slug].Title, d["ar"][slug].Title, "rooms");
            Tri(IVA.HotelManagement.Core.Helpers.LodgingUnitText.UnitKey(slug), d["tr"][slug].Unit, d["en"][slug].Unit, d["ar"][slug].Unit, "rooms");
        }

        if (newTranslations.Any())
        {
            context.Translations.AddRange(newTranslations);
            await context.SaveChangesAsync();
        }

        await EnsureFormattedTranslationDefaultsAsync(context);
    }

    // =====================================================================
    // FORMATLI ÇEVİRİLERİ GÜVENLİ HALE GETİR
    // Eski DB'de hatalı placeholder'lı kayıt varsa sadece kritik anahtarları düzeltir.
    // =====================================================================
    private static async Task EnsureFormattedTranslationDefaultsAsync(ApplicationDbContext context)
    {
        var languages = await context.Languages.ToListAsync();
        if (!languages.Any()) return;

        var defaults = new Dictionary<string, Dictionary<string, string>>
        {
            ["whatsapp.request_message"] = new()
            {
                ["tr"] = "Merhaba, #RES-{0} numaralı rezervasyonumun onay belgesini WhatsApp üzerinden alabilir miyim?\n{1}",
                ["en"] = "Hello, could I receive the confirmation document for my reservation #RES-{0} via WhatsApp?\n{1}",
                ["ar"] = "مرحبًا، هل يمكنني الحصول على مستند تأكيد حجزي رقم #RES-{0} عبر واتساب؟\n{1}"
            },
            ["confirmation.pending_note_banktransfer"] = new()
            {
                ["tr"] = "Rezervasyonunuzun kesinleşmesi için {0} saat içinde banka havalesini tamamlamanız gerekmektedir. Bu süre içinde ödeme yapılmazsa rezervasyon otomatik olarak iptal edilir.",
                ["en"] = "Please complete your bank transfer within {0} hours to confirm your reservation. If payment is not received within this time, the reservation will be automatically cancelled.",
                ["ar"] = "يرجى إتمام التحويل البنكي خلال {0} ساعة لتأكيد حجزك. إذا لم يتم الدفع خلال هذه المدة، سيتم إلغاء الحجز تلقائيًا."
            },
            ["confirmation.pending_note_westernunion"] = new()
            {
                ["tr"] = "Rezervasyonunuzun kesinleşmesi için {0} saat içinde Western Union ile ödemeyi tamamlamanız gerekmektedir. Bu süre içinde ödeme yapılmazsa rezervasyon otomatik olarak iptal edilir.",
                ["en"] = "Please complete your Western Union payment within {0} hours to confirm your reservation. If payment is not received within this time, the reservation will be automatically cancelled.",
                ["ar"] = "يرجى إتمام الدفع عبر ويسترن يونيون خلال {0} ساعة لتأكيد حجزك. إذا لم يتم الدفع خلال هذه المدة، سيتم إلغاء الحجز تلقائيًا."
            }
        };

        foreach (var language in languages)
        {
            foreach (var item in defaults)
            {
                var expected = item.Value.TryGetValue(language.Code, out var value)
                    ? value
                    : item.Value["tr"];

                var translation = await context.Translations
                    .FirstOrDefaultAsync(t => t.LanguageId == language.Id && t.Key == item.Key);

                if (translation == null)
                {
                    context.Translations.Add(new Translation
                    {
                        LanguageId = language.Id,
                        Key = item.Key,
                        Value = expected,
                        Section = item.Key.StartsWith("whatsapp.") ? "confirmation" : "confirmation",
                        UpdatedAt = DateTime.UtcNow
                    });
                    continue;
                }

                // Sadece format patlatabilecek eski/bozuk değerleri düzelt.
                if (!HasRequiredPlaceholders(translation.Value, expected))
                {
                    translation.Value = expected;
                    translation.UpdatedAt = DateTime.UtcNow;
                }
            }
        }

        await context.SaveChangesAsync();
    }

    private static bool HasRequiredPlaceholders(string? current, string expected)
    {
        if (string.IsNullOrWhiteSpace(current)) return false;

        var expectedPlaceholders = System.Text.RegularExpressions.Regex
            .Matches(expected, @"\{\d+(:[^}]*)?\}")
            .Select(m => m.Value.Split(':')[0].TrimEnd('}'))
            .ToHashSet();

        foreach (var placeholder in expectedPlaceholders)
        {
            if (!current.Contains(placeholder + "}"))
                return false;
        }

        // Hatalı şekilde desteklenmeyen {2}, {3} gibi placeholder varsa da düzelt.
        var currentIndexes = System.Text.RegularExpressions.Regex
            .Matches(current, @"\{(\d+)(:[^}]*)?\}")
            .Select(m => int.Parse(m.Groups[1].Value));

        var maxExpectedIndex = expectedPlaceholders
            .Select(p => int.Parse(p.TrimStart('{')))
            .DefaultIfEmpty(-1)
            .Max();

        return currentIndexes.All(i => i <= maxExpectedIndex);
    }
}
