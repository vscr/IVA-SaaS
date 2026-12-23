namespace IVA.HotelManagement.Core.Interfaces;

public interface IModuleService
{
    Task<bool> IsEnabledAsync(string moduleKeyOrSettingKey);
    Task<Dictionary<string, bool>> GetModuleStatesAsync();
}
