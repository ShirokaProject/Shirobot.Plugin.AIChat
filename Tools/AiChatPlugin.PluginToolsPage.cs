using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin.Config;
using ShiroBot.AiChatPlugin.Tools;
using ShiroBot.SDK.Dashboard;

namespace ShiroBot.AiChatPlugin;

public sealed partial class AiChatPlugin
{
    private readonly Lock _pluginToolsGate = new();

    private void RegisterPluginToolsPage() => Context.Dashboard.AddPage("plugin-tools", "插件工具", RenderPluginToolsPageAsync,
        icon: "extension", description: "手动选择其他插件接口并配置模型工具");

    private static string ServiceKey(string provider, string service) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(provider + "\n" + service)))[..24];

    private Task<UiNode> RenderPluginToolsPageAsync(DashboardContext page, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var candidates = PluginServiceCatalog.List(Context);
        var registrations = _config.ToolUse.PluginTools.Entries.ToArray();
        var available = candidates.Where(item => !registrations.Any(entry => entry.ProviderId == item.ProviderId && entry.Service == item.Service)).ToArray();
        var nodes = new List<UiNode?> {
            Ui.Notice("点击“接入”或“批量选择接入”即可使用接口默认设置。需要修改名称、说明或权限时，在已接入列表选择“自定义”。"),
            !_config.ToolUse.Enabled || !_config.ToolUse.PluginTools.Enabled ? Ui.Notice("工具调用或插件工具总开关已关闭；接入配置会保存，但暂不提供给模型。", "warning") : null,
            Ui.Button("refresh", "刷新接口", (_, _) => Task.FromResult(DashboardResult.Done())),
            available.Length == 0 ? null : Ui.Button("batch-register", "批量选择接入", (_, _) => Task.FromResult(DashboardResult.OpenForm("batch-register-tools"))),
            available.Length == 0 ? null : Ui.Form("batch-register-tools")
                .MultiSelect("services", "选择要接入的接口", available.Select(item =>
                    (ServiceKey(item.ProviderId, item.Service), item.ProviderId + " / " + item.Service)), required: true)
                .Submit("接入所选接口", (form, _, _) => PageToolAction(() => {
                    var names = AddDefaultPluginTools(form.Get<string[]>("services") ?? []);
                    return "已接入 " + names.Count + " 个工具，需要调整时请选择“自定义”。";
                })).AsDialog(),
            Ui.Card("可接入的插件接口", Ui.Table(available,
                    item => ServiceKey(item.ProviderId, item.Service))
                .Column("插件", item => item.ProviderId).Column("接口", item => item.Service)
                .Column("说明", item => item.Description)
                .Action("register", "接入", (item, _, _) => PageToolAction(() => {
                    var name = AddDefaultPluginTool(item.ProviderId, item.Service);
                    return "已接入：" + name + "。需要调整时请选择“自定义”。";
                }))),
            Ui.Card("已接入的工具", Ui.Table(registrations, item => ServiceKey(item.ProviderId, item.Service))
                .Column("工具名", item => item.Name).Column("插件 / 接口", item => item.ProviderId + " / " + item.Service)
                .Column("状态", item => !item.Enabled ? "已停用" : item.AdminOnly ? "仅管理员" : "已启用")
                .Action("customize", "自定义", (item, _, _) => Task.FromResult(DashboardResult.OpenForm(EditFormId(item))))
                .Action("remove", "移除", (item, _, _) => PageToolAction(() => {
                    RemovePluginTool(item); return "已移除接入。";
                }), confirm: "移除这个工具的接入？", danger: true))
        };
        foreach (var registration in registrations)
        {
            var service = candidates.FirstOrDefault(item => item.ProviderId == registration.ProviderId && item.Service == registration.Service);
            if (service is null) nodes.Add(Ui.Notice(registration.Name + " 的提供方未加载或接口已移除，接入配置已保留。", "warning"));
            nodes.Add(ToolForm(EditFormId(registration), registration).Submit("保存工具", (form, _, _) => PageToolAction(() => {
                    SavePluginTool(ReadToolForm(form, registration.ProviderId, registration.Service), registration.Name);
                    return "工具配置已保存。";
                })).AsDialog());
        }
        nodes.Add(Ui.Empty("尚未接入任何插件接口。请从候选列表手动选择。", registrations.Length == 0));
        return Task.FromResult(Ui.Column(nodes.ToArray()));
    }

    private static string EditFormId(PluginToolEntry entry) => "edit-" + ServiceKey(entry.ProviderId, entry.Service) + "-" + entry.Name;

    private static UiForm ToolForm(string id, PluginToolEntry entry) => Ui.Form(id)
        .Text("name", "模型工具名", required: true, maxLength: 64, pattern: "^[A-Za-z0-9_-]+$", value: entry?.Name)
        .TextArea("description", "工具说明覆盖（留空读取接口元数据）", maxLength: 4000, value: entry?.Description)
        .TextArea("parameters", "参数 JSON Schema 覆盖（留空读取接口元数据）", maxLength: 50000, value: entry?.Parameters)
        .TextArea("prompt", "模型使用说明（可留空）", maxLength: 20000, value: entry?.Prompt)
        .Switch("enabled", "启用", entry?.Enabled ?? true)
        .Switch("admin_only", "仅管理员可用", entry?.AdminOnly ?? true)
        .Switch("allow_proactive", "主动回复可用（还需打开全局开关）", entry?.AllowProactive ?? false);

    private static PluginToolEntry ReadToolForm(DashboardForm form, string provider, string service) => new() {
        ProviderId = provider, Service = service, Name = form.Get<string>("name")?.Trim() ?? "",
        Description = form.Get<string>("description") ?? "", Parameters = form.Get<string>("parameters") ?? "",
        Prompt = form.Get<string>("prompt") ?? "",
        Enabled = form.Get<bool>("enabled"), AdminOnly = form.Get<bool>("admin_only"), AllowProactive = form.Get<bool>("allow_proactive") };

    private string AddDefaultPluginTool(string provider, string service)
        => AddDefaultPluginTools([ServiceKey(provider, service)]).Single();

    private IReadOnlyList<string> AddDefaultPluginTools(IReadOnlyCollection<string> serviceKeys)
    {
        lock (_pluginToolsGate)
        {
            if (serviceKeys.Count == 0) throw new ArgumentException("请至少选择一个接口。");
            var entries = Context.Config.Load<PluginConfig>().ToolUse.PluginTools.Entries.ToList();
            var catalog = PluginServiceCatalog.List(Context).ToDictionary(item => ServiceKey(item.ProviderId, item.Service));
            var selected = serviceKeys.Distinct(StringComparer.Ordinal).Select(key => catalog.GetValueOrDefault(key)
                ?? throw new ArgumentException("所选接口已不可用，请刷新列表。" )).ToArray();
            var names = _tools.Names.Concat(entries.Select(entry => entry.Name)).ToHashSet(StringComparer.Ordinal);
            var added = new List<string>();
            foreach (var candidate in selected)
            {
                if (entries.Any(entry => entry.ProviderId == candidate.ProviderId && entry.Service == candidate.Service)) continue;
                var name = candidate.SuggestedName;
                for (var suffix = 2; names.Contains(name); suffix++)
                {
                    var ending = "_" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    name = candidate.SuggestedName[..Math.Min(candidate.SuggestedName.Length, 64 - ending.Length)] + ending;
                }
                var entry = new PluginToolEntry { ProviderId = candidate.ProviderId, Service = candidate.Service, Name = name,
                    Description = string.IsNullOrWhiteSpace(candidate.Description) ? "调用 " + candidate.Service + " 接口。" : "" };
                PluginServiceCatalog.Validate(entry);
                PluginServiceCatalog.Parameters(entry, candidate);
                entries.Add(entry);
                names.Add(name);
                added.Add(name);
            }
            if (added.Count == 0) throw new ArgumentException("接口已接入，请刷新列表后选择“自定义”。");
            PersistPluginTools(entries);
            return added;
        }
    }

    private void SavePluginTool(PluginToolEntry entry, string? originalName)
    {
        PluginServiceCatalog.Validate(entry);
        lock (_pluginToolsGate)
        {
            var entries = Context.Config.Load<PluginConfig>().ToolUse.PluginTools.Entries.ToList();
            var original = entries.FirstOrDefault(item => item.Name == originalName && item.ProviderId == entry.ProviderId && item.Service == entry.Service);
            if (originalName is not null && original is null) throw new ArgumentException("工具配置已变更，请刷新页面。");
            if (entries.Any(item => !ReferenceEquals(item, original) && (item.Name == entry.Name || item.ProviderId == entry.ProviderId && item.Service == entry.Service)))
                throw new ArgumentException("工具名或接口已接入，请编辑已有条目。");
            if (original is not null) entries.Remove(original);
            var candidate = PluginServiceCatalog.List(Context).FirstOrDefault(item => item.ProviderId == entry.ProviderId && item.Service == entry.Service);
            if (original is null && candidate is null) throw new ArgumentException("提供方或接口已不可用，请刷新列表。");
            if (candidate is not null) PluginServiceCatalog.Parameters(entry, candidate);
            entries.Add(entry);
            PersistPluginTools(entries);
        }
    }

    private void RemovePluginTool(PluginToolEntry entry)
    {
        lock (_pluginToolsGate)
        {
            var entries = Context.Config.Load<PluginConfig>().ToolUse.PluginTools.Entries.ToList();
            entries.RemoveAll(item => item.Name == entry.Name && item.ProviderId == entry.ProviderId && item.Service == entry.Service);
            PersistPluginTools(entries);
        }
    }

    private void PersistPluginTools(List<PluginToolEntry> entries)
    {
        // Patch only this key, retaining unrelated configuration and unknown/newer fields.
        var values = entries.Select(entry => new Dictionary<string, object> {
            ["provider_id"] = entry.ProviderId, ["service"] = entry.Service, ["name"] = entry.Name,
            ["enabled"] = entry.Enabled, ["admin_only"] = entry.AdminOnly, ["allow_proactive"] = entry.AllowProactive,
            ["description"] = entry.Description, ["parameters"] = entry.Parameters, ["prompt"] = entry.Prompt }).ToArray();
        Context.Config.SetValue("tool_use.plugin_tools.entries", values);
        _config.ToolUse.PluginTools.Entries = entries;
    }

    private static Task<DashboardResult> PageToolAction(Func<string> action)
    {
        try { return Task.FromResult(DashboardResult.Done(action())); }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        { return Task.FromResult(DashboardResult.Error(ex.Message)); }
    }
}
