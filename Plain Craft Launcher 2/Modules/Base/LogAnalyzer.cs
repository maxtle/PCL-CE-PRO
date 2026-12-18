using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace PCL;

/// <summary>
///     崩溃日志的轻量分析。
/// </summary>
/// <remarks>
///     <para>
///         与 <c>CrashAnalyzer</c> 的区别：后者需要运行中的游戏实例上下文（进程 Id、实例信息），
///         只能用于实时崩溃；本类只读日志文本，可分析任意历史日志。
///     </para>
///     <para>
///         设计目标不是穷举所有原因，而是「用一句话说清最可能的问题 + 给出一个可操作建议」。
///         规则按优先级排列，命中第一条即返回。
///     </para>
/// </remarks>
public static partial class LogAnalyzer
{
    /// <summary>一条分析结论。</summary>
    /// <param name="Cause">问题原因（面向用户的一句话）。</param>
    /// <param name="Advice">可操作建议。</param>
    /// <param name="Evidence">命中的原始日志行，便于核对。</param>
    /// <param name="Source">来源文件名。</param>
    public sealed record Analysis(string Cause, string Advice, string Evidence, string Source);

    private sealed record Rule(Regex Pattern, string Cause, string Advice);

    // 规则按「定位精度」从高到低排列，先命中先返回
    private static readonly Rule[] Rules =
    [
        new(new Regex(@"java\.lang\.OutOfMemoryError", RegexOptions.Compiled),
            "内存不足，游戏申请的内存超过了分配值",
            "把「设置 → 游戏 → 内存分配」调到 4GB 以上；若已很高，检查是否装了吃内存的模组或光影"),

        new(new Regex(@"UnsupportedClassVersionError|class file version", RegexOptions.Compiled),
            "Java 版本过低，无法运行当前游戏或模组",
            "在「设置 → 启动器 → Java」里换用更高版本的 Java（如 MC 1.17+ 需要 Java 17）"),

        new(new Regex(@"Mixin apply failed|MixinTransformerError|mixin\.injection", RegexOptions.Compiled),
            "模组之间的 Mixin 注入冲突",
            "这是最常见的一类模组冲突。逐个禁用最近安装的模组，或用模组页的「检查模组」定位"),

        new(new Regex(@"Duplicate mods|duplicate mod", RegexOptions.Compiled),
            "同一模组安装了多个版本",
            "打开模组文件夹，删掉重复的旧版本"),

        new(new Regex(@"(NoClassDefFoundError|ClassNotFoundException)\s*:?\s*(\S+)", RegexOptions.Compiled),
            "缺少某个类，通常是模组前置没装或版本不匹配",
            "用模组页的「检查模组」查看缺失的前置，补齐后再启动"),

        new(new Regex(@"NoSuchMethodError|NoSuchFieldError", RegexOptions.Compiled),
            "调用了不存在的方法或字段，多为模组与游戏版本不匹配",
            "确认模组支持当前 Minecraft 版本与加载器版本"),

        new(new Regex(@"Pixel format not accelerated", RegexOptions.Compiled),
            "显卡加速不可用，系统未启用硬件 OpenGL",
            "更新显卡驱动；或检查是否在远程桌面/虚拟机上运行"),

        new(new Regex(@"GLFW error|Failed to create window|OpenGL", RegexOptions.Compiled),
            "图形初始化失败",
            "更新显卡驱动，关闭光影，或降低游戏窗口分辨率后重试"),

        new(new Regex(@"Exception in thread ""main""", RegexOptions.Compiled),
            "Java 主线程异常，游戏在启动阶段就失败了",
            "检查 Java 版本与启动参数；若装了模组，先禁用全部模组试一次"),

        new(new Regex(@"The game crashed whilst|Crash report saved to", RegexOptions.Compiled),
            "Minecraft 本身崩溃并生成了崩溃报告",
            "查看 crash-reports 目录中的报告，或用模组页的「检查模组」排查"),
    ];

    /// <summary>
    ///     分析最新的一个日志文件。
    /// </summary>
    public static Analysis? AnalyzeLatest()
    {
        try
        {
            var dir = Path.Combine(Common.ExePath, "PCL", "Log");
            if (!Directory.Exists(dir))
                return null;

            var file = new DirectoryInfo(dir)
                .GetFiles("*.log")
                .OrderByDescending(f => f.LastWriteTime)
                .FirstOrDefault();
            if (file is null)
                return null;

            return Analyze(File.ReadAllText(file.FullName), file.Name);
        }
        catch (Exception ex)
        {
            Common.Log(ex, "读取日志失败", Common.LogLevel.Debug);
            return null;
        }
    }

    /// <summary>
    ///     分析给定日志文本。
    /// </summary>
    public static Analysis? Analyze(string text, string source = "")
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        foreach (var rule in Rules)
        {
            var match = rule.Pattern.Match(text);
            if (!match.Success)
                continue;

            return new Analysis(rule.Cause, rule.Advice, ExtractLine(text, match.Index), source);
        }

        return null;
    }

    /// <summary>取出命中位置所在的那一行，去掉时间戳等前缀，保留可核对的关键内容。</summary>
    private static string ExtractLine(string text, int index)
    {
        var start = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var end = text.IndexOf('\n', index);
        if (end < 0) end = text.Length;

        var line = text[start..end].Trim();

        // 去掉 PCL 日志的 "[时间] [级别] [线程] [模块]" 前缀
        var bracket = LogPrefix().Match(line);
        if (bracket.Success)
            line = line[bracket.Length..].Trim();

        return line.Length > 160 ? line[..160] + "…" : line;
    }

    [GeneratedRegex(@"^(\[[^\]]*\]\s*){2,5}")]
    private static partial Regex LogPrefix();
}
