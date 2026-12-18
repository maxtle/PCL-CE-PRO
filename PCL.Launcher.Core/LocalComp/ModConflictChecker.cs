using System.IO;
using System.IO.Compression;
using System.Text;

namespace PCL;

/// <summary>
///     本地模组冲突检查：前置缺失、版本不兼容、重复同类、模组主动声明的冲突，
///     以及「同名类冲突」（需要读取 jar 条目列表，属于唯一会触碰 jar 的检查项）。
///     除同名类检测外，其余均复用 <see cref="LocalCompFile" /> 已解析好的元数据。
/// </summary>
public static class ModConflictChecker
{
    /// <summary>
    ///     这些依赖目标不是模组，无法按模组依赖关系判定，直接跳过以免误报。
    /// </summary>
    private static readonly HashSet<string> NonModDependencyIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "minecraft", "java", "fabricloader", "fabric-loader", "quilt_loader", "quilt-loader",
        "forge", "neoforge", "fabric", "quilt", "fabric-api-base"
    };

    /// <summary>一条检查结果。</summary>
    /// <param name="Kind">问题类型，如「前置缺失」「版本不兼容」「重复」「冲突」。</param>
    /// <param name="ModId">相关的模组 Id。</param>
    /// <param name="Message">给人看的描述。</param>
    /// <param name="FileName">出问题的文件，可能为空。</param>
    public sealed record Issue(string Kind, string ModId, string Message, string? FileName);

    /// <summary>
    ///     检查一组本地模组文件，返回所有发现的问题。
    /// </summary>
    /// <param name="mods">模组文件列表，通常直接扫描 mods 目录得到。</param>
    public static List<Issue> Check(IEnumerable<LocalComp.LocalCompFile> mods)
    {
        var issues = new List<Issue>();

        // 已禁用的模组不会生效，既不算「已安装」，也不参与重复检测
        var active = mods
            .Where(m => m.State == LocalComp.LocalCompFile.LocalFileStatus.Fine)
            .ToList();

        // 已安装索引：主 ModId 加上 ProvidedIds（multi-mod jar 的兄弟 id 与 Fabric provides）
        var installed = new Dictionary<string, (LocalComp.LocalCompFile file, string? version)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var mod in active)
        {
            if (!string.IsNullOrWhiteSpace(mod.ModId) && !installed.ContainsKey(mod.ModId))
                installed[mod.ModId] = (mod, mod.Version);

            foreach (var provided in mod.ProvidedIds)
            {
                if (string.IsNullOrWhiteSpace(provided) || installed.ContainsKey(provided))
                    continue;

                installed[provided] = (mod, mod.Version);
            }
        }

        // 1. 重复同类：同一个 ModId 出现在多个文件里
        foreach (var group in active
                     .Where(m => !string.IsNullOrWhiteSpace(m.ModId))
                     .GroupBy(m => m.ModId!, StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1))
        {
            issues.Add(new Issue(
                "重复",
                group.Key,
                $"检测到 {group.Count()} 个文件都提供了 {group.Key}",
                string.Join("、", group.Select(f => f.FileName))));
        }

        // 2. 前置缺失：仅判断依赖 id 是否存在，并把「依赖同一个缺失前置」的模组合并成一条。
        //    不在此处做「版本不兼容」比较——Forge/NeoForge 的依赖约束是 Minecraft 版本区间，
        //    Fabric/Quilt 的约束是模组自身版本谓词，量纲不同，比较必然误报。
        //    key = 缺失的前置 id，value = 依赖它的模组名（去重、保序）。
        var missingByDependency = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in active)
        {
            foreach (var dependency in mod.DependencyDeclarations)
            {
                var id = dependency.Id;
                if (string.IsNullOrWhiteSpace(id) || dependency.Optional || NonModDependencyIds.Contains(id))
                    continue;
                if (installed.ContainsKey(id))
                    continue;

                if (!missingByDependency.TryGetValue(id, out var dependents))
                {
                    dependents = [];
                    missingByDependency[id] = dependents;
                }

                var name = mod.Name ?? mod.ModId ?? id;
                if (!dependents.Contains(name, StringComparer.OrdinalIgnoreCase))
                    dependents.Add(name);
            }
        }

        foreach (var pair in missingByDependency)
        {
            var id = pair.Key;
            var dependents = pair.Value;
            var who = dependents.Count switch
            {
                0 => "",
                1 => dependents[0],
                _ => string.Join("、", dependents)
            };
            issues.Add(new Issue(
                "前置缺失",
                id,
                $"缺少 {id}，被 {who} 依赖",
                null));
        }

        // 3. 模组主动声明的不兼容
        foreach (var mod in active)
        {
            foreach (var conflict in mod.ConflictDeclarations)
            {
                var target = conflict.Target;
                if (string.IsNullOrWhiteSpace(target) || !installed.ContainsKey(target))
                    continue;

                issues.Add(new Issue(
                    "冲突",
                    target,
                    $"{mod.Name} 声明与 {target} 不兼容" + (conflict.Hard ? "（硬冲突）" : ""),
                    mod.FileName));
            }
        }

        // 5. 同名类冲突：两个模组提供相同的 class，运行时必然互相覆盖
        issues.AddRange(CheckDuplicateClasses(active));

        return issues;
    }

    /// <summary>
    ///     把检查结果整理成可直接展示给用户的文本报告（紧凑排版）。
    /// </summary>
    public static string BuildReport(List<Issue> issues)
    {
        if (issues.Count == 0)
            return "未发现问题：前置依赖均已满足，也没有检测到重复或冲突。";

        var builder = new StringBuilder();
        builder.Append("发现 ").Append(issues.Count).Append(" 个问题：");

        foreach (var issue in issues)
        {
            builder.Append("\n\n[").Append(issue.Kind).Append("] ").Append(issue.ModId);
            builder.Append('\n').Append("  ").Append(issue.Message);
            if (!string.IsNullOrWhiteSpace(issue.FileName))
                builder.Append("（").Append(issue.FileName).Append('）');
        }

        builder.Append("\n\n结果仅供参考，部分模组自身标注的信息可能有误。");
        return builder.ToString();
    }
    /// <summary>
    ///     检测同名类冲突。
    /// </summary>
    /// <remarks>
    ///     原理：多个模组若在 jar 里提供了相同路径的 .class，类加载器只会加载其中一个，
    ///     另一个的代码永远不会生效，表现为「某个模组装了但没效果」或直接崩溃。
    ///     这是模组冲突的技术根因之一，且可以完全静态判断，不需要启动游戏。
    ///     为抑制噪音（大量模组会各自 shade 公共库），只报告重复类达到阈值的模组对。
    /// </remarks>
    private static IEnumerable<Issue> CheckDuplicateClasses(IReadOnlyList<LocalComp.LocalCompFile> mods)
    {
        const int minDuplicatesToReport = 5;

        // 类路径 -> 首次提供它的模组（每个模组最多记一次，避免同一 jar 内重复计数）
        var owners = new Dictionary<string, HashSet<LocalComp.LocalCompFile>>(StringComparer.Ordinal);

        foreach (var mod in mods)
        {
            try
            {
                using var zip = ZipFile.OpenRead(mod.path);
                foreach (var entry in zip.Entries)
                {
                    var name = entry.FullName;
                    if (name.Length == 0) continue;
                    if (!name.EndsWith(".class", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)) continue;

                    if (!owners.TryGetValue(name, out var set))
                        owners[name] = set = [];

                    // 已记录两个来源就够了，不再累加以控制内存
                    if (set.Count < 2)
                        set.Add(mod);
                }
            }
            catch
            {
                // 单个 jar 读取失败（损坏、被占用）不影响其余模组的检测
            }
        }

        // 汇总「模组对 -> 重复类列表」
        var pairs = new Dictionary<(LocalComp.LocalCompFile A, LocalComp.LocalCompFile B), List<string>>();
        foreach (var (className, set) in owners)
        {
            if (set.Count < 2) continue;

            var list = set.ToList();
            for (var i = 0; i < list.Count; i++)
            for (var j = i + 1; j < list.Count; j++)
            {
                var key = (list[i], list[j]);
                if (!pairs.TryGetValue(key, out var names))
                    pairs[key] = names = [];
                names.Add(className);
            }
        }

        foreach (var ((a, b), classes) in pairs.Where(pair => pair.Value.Count >= minDuplicatesToReport))
        {
            var sample = classes[0].Replace('/', '.');
            if (sample.EndsWith(".class", StringComparison.OrdinalIgnoreCase))
                sample = sample[..^6];

            var modA = string.IsNullOrWhiteSpace(a.ModId) ? Path.GetFileName(a.path) : a.ModId!;
            var modB = string.IsNullOrWhiteSpace(b.ModId) ? Path.GetFileName(b.path) : b.ModId!;

            yield return new Issue(
                "同名类冲突",
                modA,
                $"{modA} 与 {modB} 提供了 {classes.Count} 个相同的类（例如 {sample}），" +
                "同时安装会互相覆盖，建议只保留其中一个",
                Path.GetFileName(a.path));
        }
    }

}
