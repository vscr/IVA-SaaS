namespace IVA.HotelManagement.Core.DTOs;

/// <summary>Bugün ekranında onay bekleyen rezervasyonun önizlemesi (tekli ya da web grubu) ve onay sürümü.</summary>
public sealed class DashboardApprovalDto
{
    public int Id { get; set; }
    /// <summary>Gösterilen kayıtların özet sürümü; onay yalnız aynı sürümle yapılır.</summary>
    public string Version { get; set; } = "";
    public List<ReservationConfirmDto> Rooms { get; set; } = new();
    public bool IsGroup { get; set; }
}
