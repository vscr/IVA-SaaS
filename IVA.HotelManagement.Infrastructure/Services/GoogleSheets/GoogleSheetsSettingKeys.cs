namespace IVA.HotelManagement.Infrastructure.Services.GoogleSheets;

/// <summary>
/// Kaynak S ile aynı ayar anahtarları ve varsayılanlar. Otelin Google Sheets ekranında düzenlenir.
/// Kimlik bu düz ayarlara girmez; TenantGoogleSheetsCredentialStore kullanılır.
/// </summary>
public static class GoogleSheetsSettingKeys
{
    public const string SyncEnabled = "google_sheets_sync_enabled";
    public const string SyncIntervalMinutes = "google_sheets_sync_interval_minutes";
    public const string SpreadsheetId = "google_sheets_spreadsheet_id";

    /// <summary>Kaynağın eski dosya yolu anahtarı. Importer taşır; SaaS çalışma yolunda kullanılmaz.</summary>
    public const string CredentialsPath = "google_sheets_credentials_path";

    public const string ExpensesTabName = "google_sheets_expenses_tab_name";
    public const string PastDaysToSync = "google_sheets_past_days_to_sync";
    /// <summary>Bugünden kaç AY geriye kadar oda günleri yeniden senkronlanır. Geç yapılan
    /// ödemelerin (ör. konaklamadan sonra gelen havale) "Ödenen" kolonuna yansıması için —
    /// bu pencere içindeki geçmiş satırlar her döngüde DB'den tazelenir.</summary>
    public const string PastMonthsToSync = "google_sheets_past_months_to_sync";
    public const string FutureMonthsToSync = "google_sheets_future_months_to_sync";
    public const string EmptyGuestCountPlaceholder = "google_sheets_empty_guest_count_placeholder";
    public const string EmptyPaymentMethodPlaceholder = "google_sheets_empty_payment_method_placeholder";
    public const string DefaultCurrencyLabel = "google_sheets_default_currency_label";

    /// <summary>İçsel kullanım — son senkronize edilen Expense.Id, kullanıcıya gösterilmez.</summary>
    public const string LastSyncedExpenseId = "google_sheets_last_expense_id";

    /// <summary>İçsel kullanım (22.10.2026) — son senkronun sonucu, JSON (<see cref="GoogleSheetsSyncStatus"/>).</summary>
    public const string LastRun = "google_sheets_last_run";

    /// <summary>İçsel kullanım (22.10.2026) — en az bir satırın yazıldığı son senkronun zamanı, UTC "o" biçimi.</summary>
    public const string LastSuccessUtc = "google_sheets_last_success_utc";

    /// <summary>Bu tarihten ÖNCEKİ giderler senkronize edilmez (ör. 2023-2025 geçmiş veri
    /// toplu olarak sheet'e dökülmesin diye). Format: "yyyy-MM-dd".</summary>
    public const string ExpensesMinDate = "google_sheets_expenses_min_date";

    public const string DefaultExpensesTabName = "Kasa - Giderler";
    public const int DefaultPastDaysToSync = 3;
    public const int DefaultPastMonthsToSync = 1;
    public const int DefaultFutureMonthsToSync = 6;
    public const string DefaultEmptyGuestCountPlaceholder = "----";
    public const string DefaultEmptyPaymentMethodPlaceholder = "------";
    public const string DefaultCurrencyLabelValue = "TL";
    public const int DefaultSyncIntervalMinutes = 15;
    public const string DefaultExpensesMinDate = "2026-01-01";
}
