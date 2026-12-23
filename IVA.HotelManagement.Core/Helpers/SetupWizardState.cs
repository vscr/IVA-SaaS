using System.Text.Json;
using System.Text.Json.Serialization;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// İlk kurulum sihirbazının ilerleyişi (<see cref="SettingKey"/>, JSON). Her adım kendi verisini kaydedince "bitti"
/// işaretlenir; sahip çıkıp sonra kaldığı adımdan devam eder. <see cref="RoomTypeIds"/> sihirbazın açtığı oda tiplerini
/// tutar: 2. adım tekrar kaydedilince bu tipler güncellenir, kopya açılmaz.
/// </summary>
public sealed class SetupWizardState
{
    public const string SettingKey = "setup_wizard_state";

    /// <summary>4. adımda "Oranları kontrol ettim" ile kurallar, vergi ve iptal koşulları onaylandı.</summary>
    public const string RulesConfirmedKey = "setup_rules_confirmed";
    public const int Version = 2;
    public const int FirstStep = 1;
    public const int LastStep = 9;

    /// <summary>Atlanabilen adımlar: diller ve içerik, görseller, yasal bilgiler.</summary>
    public static readonly IReadOnlySet<int> SkippableSteps = new HashSet<int> { 6, 7, 8 };

    [JsonPropertyName("v")] public int V { get; set; } = Version;
    [JsonPropertyName("done")] public List<int> Done { get; set; } = new();
    [JsonPropertyName("roomTypeIds")] public List<int> RoomTypeIds { get; set; } = new();

    /// <summary>2. adımda son kaydedilen giriş biçimi: <see cref="UnitsMode"/> ya da <see cref="TypesMode"/>; boşsa henüz kaydedilmedi.</summary>
    [JsonPropertyName("roomsMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RoomsMode { get; set; }

    /// <summary>Her birim ayrı: birim başına bir oda tipi ve bir oda.</summary>
    public const string UnitsMode = "units";

    /// <summary>Oda tipi kullan: bir tipten birden çok oda.</summary>
    public const string TypesMode = "types";

    public static SetupWizardState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new SetupWizardState();
        try
        {
            var state = JsonSerializer.Deserialize<SetupWizardState>(json) ?? new SetupWizardState();
            state.Done = state.Done.Where(s => s is >= FirstStep and <= LastStep).Distinct().Order().ToList();
            state.RoomTypeIds = state.RoomTypeIds.Where(id => id > 0).Distinct().ToList();
            state.RoomsMode = state.RoomsMode is UnitsMode or TypesMode ? state.RoomsMode : null;
            return state;
        }
        catch (JsonException)
        {
            return new SetupWizardState();
        }
    }

    public string Serialize() => JsonSerializer.Serialize(this);

    public bool IsDone(int step) => Done.Contains(step);

    public void MarkDone(int step)
    {
        if (step is < FirstStep or > LastStep || Done.Contains(step)) return;
        Done.Add(step);
        Done.Sort();
    }

    /// <summary>Henüz bitmemiş ilk adım; hepsi bittiyse son adım (özet).</summary>
    public int CurrentStep
    {
        get
        {
            for (var step = FirstStep; step < LastStep; step++)
                if (!Done.Contains(step)) return step;
            return LastStep;
        }
    }

    /// <summary>Biten adımlara ve sıradaki adıma gidilebilir; daha ilerisine atlanamaz.</summary>
    public bool CanOpen(int step) => step >= FirstStep && step <= LastStep && step <= CurrentStep;

    /// <summary>Özet ve yayın için 1–8 arası bütün adımlar bitmiş (ya da atlanmış) olmalı.</summary>
    public bool AllStepsBeforeSummaryDone =>
        Enumerable.Range(FirstStep, LastStep - FirstStep).All(Done.Contains);
}
