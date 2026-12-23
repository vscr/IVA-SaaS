namespace IVA.HotelManagement.Core.DTOs;

/// <summary>Panel üst çubuğundaki misafir mesajı kutusu: okunmamış sayısı + en yeni okunmamışlar.</summary>
public sealed class ContactInboxSnapshot
{
    public int Unread { get; set; }
    public List<ContactInboxItem> Latest { get; set; } = new();
}

public sealed class ContactInboxItem
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>Mesajın tek satıra indirilmiş, kısaltılmış başı.</summary>
    public string Preview { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
