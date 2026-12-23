using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Application.Services;

public class ModuleService : IModuleService
{
    private readonly ISiteSettingService _settingService;

    public ModuleService(ISiteSettingService settingService)
    {
        _settingService = settingService;
    }

    public async Task<bool> IsEnabledAsync(string moduleKeyOrSettingKey)
    {
        var settingKey = ModuleKeys.ToSettingKey(moduleKeyOrSettingKey);
        var value = await _settingService.GetValueAsync(settingKey);

        if (string.IsNullOrWhiteSpace(value))
            return GetDefaultValue(settingKey);

        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<Dictionary<string, bool>> GetModuleStatesAsync()
    {
        var settings = await _settingService.GetAllAsync();
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in ModuleKeys.SettingKeys)
        {
            result[pair.Key] = TryParseBool(settings.GetValueOrDefault(pair.Value), GetDefaultValue(pair.Value));
            result[pair.Value] = result[pair.Key];
        }

        return result;
    }

    private static bool TryParseBool(string? value, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;

        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
    }

    private static bool GetDefaultValue(string settingKey) => settingKey switch
    {
        "module_extra_services_enabled" => true,
        "module_pdf_confirmation_enabled" => true,
        _ => false
    };
}
