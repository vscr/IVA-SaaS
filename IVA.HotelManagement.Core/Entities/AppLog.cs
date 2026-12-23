using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Serilog (Sinks.MSSqlServer) tarafından otomatik oluşturulan "AppLogs" tablosuna
/// salt-okunur (+ silme) erişim için kullanılan entity.
/// Bu tablo EF migration'ları ile yönetilmez (ExcludeFromMigrations).
/// </summary>
[Table("AppLogs")]
public class AppLog
{
    [Key]
    public int Id { get; set; }

    public string? Message { get; set; }

    public string? MessageTemplate { get; set; }

    [MaxLength(128)]
    public string? Level { get; set; }

    public DateTime TimeStamp { get; set; }

    public string? Exception { get; set; }

    public string? Properties { get; set; }

    /// <summary>Ek kolon: ödeme akışları gibi işlemleri tek conversation altında gruplamak için.</summary>
    [MaxLength(100)]
    public string? ConversationId { get; set; }
}