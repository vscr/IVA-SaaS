using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

public interface ISiteSettingService
{
    Task<string?> GetValueAsync(string key);
    Task<Dictionary<string, string?>> GetAllAsync();
    Task SetValueAsync(string key, string? value);
}