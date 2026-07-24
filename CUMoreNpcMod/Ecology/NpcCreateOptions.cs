namespace CUMoreNpcMod.Ecology;

public sealed class NpcCreateOptions
{
    public string? SkinName { get; set; }
    public int? VoiceType { get; set; }
    public int? Strength { get; set; }
    public int? Resistance { get; set; }
    public int? Intelligence { get; set; }
    public bool SkipRandomEquipment { get; set; }
}
