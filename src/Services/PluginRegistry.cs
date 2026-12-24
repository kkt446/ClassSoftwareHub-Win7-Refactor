using System;
using System.Collections.Generic;
using System.Linq;
using ClassSoftwareHub.Desktop.Data;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 第三方扩展注册入口（2026-12-11 新增）。
///
/// <para>
/// 背景：本仓库原来的工具清单 <see cref="ToolCatalog.All"/> 是硬编码的 <c>readonly List</c>，
/// 导航、搜索索引、侧边栏模块全都直接读它 —— 外部插件没有任何地方可以"挂进去"。
/// 这个类提供唯一的注册口，插件在启动早期调用即可让工具出现在导航/搜索/侧边栏里。
/// </para>
///
/// <para>
/// ⚠️ 设计约束（改之前先读完）：
/// <list type="number">
///   <item><b>只增不改</b>：<see cref="ToolCatalog.All"/> 仍是内置工具的**唯一事实源**，
///         插件工具单独存在 <see cref="_tools"/> 里，两者由 <see cref="AllTools"/> 合并。
///         这样内置清单永远可预测，出问题时能一键判定"是不是插件带进来的"。</item>
///   <item><b>Id 必须带前缀</b>：插件工具的 Id 强制带 <see cref="PluginIdPrefix"/>，
///         避免与内置 Id 撞车（撞车会让导航按 Id 反查拿到错误页面）。</item>
///   <item><b>失败不致命</b>：注册重复 / Id 非法只记日志并返回 false，
///         绝不抛异常 —— 插件的问题不该让主程序起不来。</item>
/// </list>
/// </para>
///
/// <para>
/// 用法（插件侧）：
/// <code>
/// PluginRegistry.RegisterTool(new ToolDef
/// {
///     Id = "plugin.my-tool",              // 必须以 plugin. 开头
///     Name = "我的工具",
///     Desc = "一句话说明",
///     Glyph = "\uE8A5",
///     Page = typeof(MyToolPage),          // 你自己的 UserControl 子类
///     Group = ToolGroup.Classroom,
/// }, owner: "my-plugin");
/// </code>
/// </para>
/// </summary>
public static class PluginRegistry
{
    /// <summary>插件工具 Id 的强制前缀。⛔ 改这个值等于让所有已注册插件的 Id 失效。</summary>
    public const string PluginIdPrefix = "plugin.";

    private static readonly object Gate = new();
    private static readonly List<ToolDef> _tools = new();
    private static readonly Dictionary<string, string> _owners = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本进程里注册进来的插件工具（不含内置）。只读快照，供排障与"关于"页展示。</summary>
    public static IReadOnlyList<ToolDef> PluginTools
    {
        get { lock (Gate) return _tools.ToList(); }
    }

    /// <summary>某个工具 Id 由哪个插件注册（内置工具返回 null）。</summary>
    public static string? OwnerOf(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (Gate) return _owners.TryGetValue(id, out var owner) ? owner : null;
    }

    /// <summary>
    /// 注册一个插件工具。返回 false = 被拒绝（原因见日志），绝不抛异常。
    /// </summary>
    /// <param name="def">工具定义。Id 必须以 <see cref="PluginIdPrefix"/> 开头。</param>
    /// <param name="owner">插件标识（写进日志，便于定位是谁带进来的）。</param>
    public static bool RegisterTool(ToolDef def, string owner)
    {
        if (def is null) return Reject("工具定义为空", owner);

        var id = def.Id ?? "";
        if (!id.StartsWith(PluginIdPrefix, StringComparison.OrdinalIgnoreCase))
            return Reject("Id 必须以 \"" + PluginIdPrefix + "\" 开头（避免与内置工具撞车）：" + id, owner);

        if (def.Page is null)
            return Reject("Page 不能为空（导航按它反查页面类型）：" + id, owner);

        // 页面类型必须是控件，否则 ContentFrame.Navigate 会在运行时抛
        if (!typeof(Avalonia.Controls.Control).IsAssignableFrom(def.Page))
            return Reject("Page 必须是 Avalonia 控件类型：" + def.Page.FullName, owner);

        lock (Gate)
        {
            // 内置工具优先：插件不许占用内置 Id
            if (ToolCatalog.All.Any(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)))
                return Reject("与内置工具 Id 冲突：" + id, owner);

            if (_owners.ContainsKey(id))
                return Reject("该 Id 已被插件 " + _owners[id] + " 注册：" + id, owner);

            _tools.Add(def);
            _owners[id] = owner ?? "";
        }

        Core.AppLog.Info("plugin", "注册工具｜Id=" + id + "｜名称=" + def.Name + "｜插件=" + owner);
        return true;
    }

    /// <summary>
    /// 内置 + 插件工具的合并视图。导航、搜索索引、侧边栏模块应改读这个而不是 ToolCatalog.All。
    ///
    /// <para>
    /// ⚠️ 顺序固定为「内置在前、插件在后」：导航栏位置稳定，插件不会把内置项挤走。
    /// </para>
    /// </summary>
    public static IReadOnlyList<ToolDef> AllTools
    {
        get
        {
            lock (Gate)
            {
                if (_tools.Count == 0) return ToolCatalog.All;
                var merged = new List<ToolDef>(ToolCatalog.All.Count + _tools.Count);
                merged.AddRange(ToolCatalog.All);
                merged.AddRange(_tools);
                return merged;
            }
        }
    }

    /// <summary>按 Id 找工具（先内置、后插件）。等价于原来 <c>ToolCatalog.All.FirstOrDefault(...)</c>。</summary>
    public static ToolDef? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return AllTools.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>清空所有插件注册（仅用于测试/重载场景）。</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _tools.Clear();
            _owners.Clear();
        }
    }

    private static bool Reject(string reason, string owner)
    {
        try { Core.AppLog.Warning("plugin", "注册被拒｜插件=" + (owner ?? "?") + "｜原因=" + reason); }
        catch (Exception __ex) { AppLog.Catch("svc", "PluginRegistry", __ex, LogLevel.Debug); }
        return false;
    }
}
