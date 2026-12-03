namespace VrcTranslator;

public sealed record BuiltinCorrectionGroup(string Replacement, IReadOnlyList<string> Patterns);

public static class BuiltinCorrectionDictionary
{
    public static IReadOnlyList<BuiltinCorrectionGroup> Groups { get; } = Array.AsReadOnly(new BuiltinCorrectionGroup[]
    {
        // VRChat 平台与核心术语
        new("VRChat", ["VR chat", "Vrchat", "VR Cat", "VRCat", "VR恰特", "VR查特", "VR擦特", "维阿恰特"]),
        new("VRC", ["V R C", "微儿西", "微阿西", "威阿西"]),
        new("VRCX", ["V R C X", "V R C ex", "微阿西X"]),
        new("OSC", ["O S C"]),
        new("EAC", ["E A C"]),
        new("PCVR", ["P C V R", "PC VR"]),
        new("SDK", ["S D K"]),
        new("PhysBones", ["fiz bones", "fizz bones", "physics bones", "Phys Bones", "phis bones"]),
        new("GoGo Loco", ["GoGoLoco", "gogo loco", "狗狗洛可"]),
        new("UdonSharp", ["Udon Sharp"]),
        new("Avatar", ["阿瓦塔"]),
        new("Unity", ["尤尼蒂", "优尼蒂"]),
        new("Blender", ["布兰德"]),
        new("Booth", ["布斯网"]),
        new("Shader", ["谢德"]),

        // 追踪与 VR 硬件
        new("FBT", ["F B T"]),
        new("全追", ["全锥", "全吹", "拳追", "圈追", "泉追"]),
        new("半追", ["半锥", "办追"]),
        new("面追", ["面锥", "棉追"]),
        new("眼追", ["眼锥", "演追"]),
        new("手追", ["手锥"]),
        new("脚追", ["脚锥"]),
        new("腰追", ["腰锥"]),
        new("SlimeVR", ["Slime VR", "史莱姆VR", "史莱姆 VR"]),
        new("Virtual Desktop", ["virtual desktop"]),
        new("Bigscreen Beyond", ["Big screen beyond"]),
        new("Quest 3", ["Quest3", "奎斯特3", "奎斯特 3"]),
        new("Quest 2", ["Quest2", "奎斯特2", "奎斯特 2"]),
        new("Pico 4", ["Pico4", "皮克4", "皮克 4"]),
        new("Valve Index", ["Valve index", "V社Index"]),
        new("Vive Tracker", ["Vive tracker", "外夫追踪器"]),
        new("Tundra Tracker", ["Tundra tracker", "苔原追踪器"]),

        // 常见 VRChat 中文黑话与语音误识别
        new("动骨", ["冻骨", "懂骨", "洞骨"]),
        new("换模", ["换魔", "唤模"]),
        new("改模", ["改魔", "盖模"]),
        new("穿模", ["穿魔", "川模"]),
        new("卡模", ["卡魔"]),
        new("捏模", ["捏魔"]),
        new("刷模", ["刷魔"]),
        new("串流", ["穿流", "钏流"]),
        new("面数", ["棉数"]),
        new("材质球", ["才质球"]),
        new("贴图", ["铁图"]),
        new("跑图", ["泡图"]),
        new("挂机", ["刮机"]),
        new("镜子前", ["静子前"]),
        new("拉黑", ["辣黑"]),
        new("加好友", ["家好友"]),
        new("开麦", ["开脉", "凯麦"]),
        new("闭麦", ["壁麦", "必麦", "毕麦"]),
        new("炸麦", ["榨麦"]),
        new("麦炸了", ["脉炸了"]),
        new("好友房", ["好友防"]),
        new("邀请房", ["邀请防"]),

        // 热门模型与常见世界名
        new("Kipfel", ["Keepful", "Kipful", "Kip fell", "基普菲尔"]),
        new("Mamehinata", ["Mame hinata", "玛梅日向"]),
        new("Selestia", ["Celestia", "赛勒斯蒂亚"]),
        new("Shinano", ["Shina no"]),
        new("Milltina", ["Miltina", "Mill tina"]),
        new("Lasyusha", ["Lasyu sha"]),
        new("Manuka", ["Ma nuka"]),
        new("Chocolat", ["Choco lat"]),
        new("JP Tutorial", ["J P Tutorial", "JP tutorial"]),
        new("Midnight Rooftop", ["midnight rooftop"]),
        new("Popcorn Palace", ["popcorn palace"]),
        new("Murder 4", ["Murder4"]),
    });

    public static IReadOnlyList<RecognitionCorrection> Rules { get; } = BuildRules();

    public static int RuleCount => Rules.Count;

    public static string FormatPreview() => string.Join(Environment.NewLine,
        Groups.Select(group => $"{string.Join("、", group.Patterns)} → {group.Replacement}"));

    private static IReadOnlyList<RecognitionCorrection> BuildRules()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rules = new List<RecognitionCorrection>(160);
        foreach (var group in Groups)
        {
            foreach (string pattern in group.Patterns)
            {
                if (!seen.Add(pattern))
                    throw new InvalidOperationException($"内置纠错词库存在重复词条：{pattern}");
                rules.Add(new RecognitionCorrection(pattern, group.Replacement));
            }
        }
        return Array.AsReadOnly(rules.ToArray());
    }
}
