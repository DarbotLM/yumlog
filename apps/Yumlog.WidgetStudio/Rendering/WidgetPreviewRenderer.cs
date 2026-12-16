using System.Net;
using System.Text;
using System.Text.Json;
using Yumlog.WidgetStudio.Domain;
using Yumlog.WidgetStudio.Validation;

namespace Yumlog.WidgetStudio.Rendering;

public static class WidgetPreviewRenderer
{
    public static string Render(WidgetStudioProject project, WidgetValidationReport? report = null)
    {
        var widget = project.Widget;
        var validation = report ?? WidgetStudioValidator.Validate(project);
        var builder = new StringBuilder();
        var capabilities = widget.Capabilities
            .GroupBy(capability => capability.Kind, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        builder.AppendLine("<!doctype html>");
        builder.AppendLine("<html lang=\"en\" data-theme=\"dark\">");
        builder.AppendLine("<head>");
        builder.AppendLine("  <meta charset=\"utf-8\" />");
        builder.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        builder.AppendLine($"  <title>{Encode(widget.DisplayName)} · Widget Studio</title>");
        builder.AppendLine("""
            <script>
              (() => {
                const param = new URLSearchParams(window.location.search).get("clawpilotTheme");
                const theme =
                  param || (window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light");
                document.documentElement.setAttribute("data-theme", theme);
              })();
            </script>
            """);
        builder.AppendLine("  <style>");
        builder.AppendLine(Styles);
        builder.AppendLine("  </style>");
        builder.AppendLine("</head>");
        builder.AppendLine("<body>");
        builder.AppendLine("""
            <header class="app-header">
              <div class="brand"><span class="brand-mark" aria-hidden="true">Y</span><span>Yumlog Studio <small>Widget Studio</small></span></div>
              <div class="header-actions">
                <button id="flip-card" class="button" type="button">JSON view</button>
                <button id="copy-manifest" class="button primary" type="button">Copy manifest</button>
              </div>
            </header>
            """);
        builder.AppendLine("  <div class=\"app-body\">");
        builder.AppendLine("    <aside class=\"library\" aria-label=\"Widget Studio workspace\">");
        builder.AppendLine("      <div class=\"workspace-kicker\">Workspace</div>");
        builder.AppendLine("      <div class=\"workspace-card\">");
        builder.AppendLine("        <span class=\"workspace-mark\" aria-hidden=\"true\">WS</span>");
        builder.AppendLine($"        <span><strong>{Encode(project.Name)}</strong><small>{Encode(project.ProjectId)}</small></span>");
        builder.AppendLine("      </div>");
        builder.AppendLine("      <section class=\"sidebar-section\"><h2>Project</h2>");
        builder.AppendLine(RenderFacts([
            ("Widget", widget.Id),
            ("Schema", project.SchemaVersion),
            ("Version", project.Version),
            ("Layout", widget.Render.Layout),
            ("Kind", widget.Kind)
        ]));
        builder.AppendLine("      </section>");
        builder.AppendLine("      <section class=\"sidebar-section\"><h2>Modes</h2>");
        builder.AppendLine("        <button class=\"rail-link\" data-tab-target=\"overview\" type=\"button\">Overview</button>");
        builder.AppendLine("        <button class=\"rail-link\" data-tab-target=\"sources\" type=\"button\">Sources</button>");
        builder.AppendLine("        <button class=\"rail-link\" data-tab-target=\"render\" type=\"button\">Render</button>");
        builder.AppendLine("        <button class=\"rail-link\" data-tab-target=\"capabilities\" type=\"button\">Capabilities</button>");
        builder.AppendLine("        <button class=\"rail-link\" data-tab-target=\"validation\" type=\"button\">Validation</button>");
        builder.AppendLine("      </section>");
        builder.AppendLine("      <div class=\"library-footer\">");
        builder.AppendLine($"        <span class=\"local-status\"><span aria-hidden=\"true\"></span>{(validation.IsValid ? "Package ready" : "Validation blocked")}</span>");
        builder.AppendLine("        <span class=\"muted\">Static authoring preview · no endpoint calls</span>");
        builder.AppendLine("      </div>");
        builder.AppendLine("    </aside>");
        builder.AppendLine("    <main>");
        builder.AppendLine("      <header class=\"workspace-header\">");
        builder.AppendLine("        <div class=\"workspace-heading\">");
        builder.AppendLine($"          <h1>{Encode(widget.DisplayName)}</h1>");
        builder.AppendLine($"          <p>{Encode(widget.Description)}</p>");
        builder.AppendLine("        </div>");
        builder.AppendLine($"        <div class=\"connection-status\"><span class=\"status-dot {(validation.IsValid ? "" : "warning")}\" aria-hidden=\"true\"></span><span>{validation.Issues.Count} issue(s)</span></div>");
        builder.AppendLine("      </header>");
        builder.AppendLine("      <section class=\"agent-card\">");
        builder.AppendLine("        <header class=\"card-header\"><div class=\"card-identity\"><span class=\"card-glyph\" aria-hidden=\"true\">◇</span><h2 id=\"card-title\">Overview</h2></div><span class=\"badge\">" +
                           Encode(widget.Render.Theme) + " · " + Encode(widget.RefreshCadence.Mode) + "</span></header>");
        builder.AppendLine("        <div class=\"card-body\">");
        builder.AppendLine("          <section class=\"faces\">");
        builder.AppendLine($"            <div id=\"front-face\" class=\"face\" data-capability-count=\"{widget.Capabilities.Length}\">");
        builder.AppendLine(RenderPanel("overview", "Overview", "Contract summary and package handoff state.",
            RenderMetrics([
                ("Data sources", widget.DataSources.Length.ToString()),
                ("APIM bindings", widget.ApimBindings.Length.ToString()),
                ("Capabilities", widget.Capabilities.Length.ToString())
            ]) +
            "<div class=\"data-grid\">" +
            RenderCard("Widget contract", widget.Description, widget.Id) +
            RenderCard("Package", project.Package.Format, project.Package.PackageId) +
            RenderCard("Refresh cadence", $"{widget.RefreshCadence.Mode} · {widget.RefreshCadence.IntervalSeconds}s interval · stale after {widget.RefreshCadence.StaleAfterSeconds}s", "") +
            "</div>", active: true));
        builder.AppendLine(RenderPanel("sources", "Sources and actions", "Inputs, ACP envelopes, and APIM operation bindings declared by this project.",
            RenderMetrics([
                ("ACP actions", widget.AcpActions.Length.ToString()),
                ("Bindings", widget.Render.Bindings.Length.ToString()),
                ("Tags", widget.Tags.Length.ToString())
            ]) +
            "<div class=\"data-grid\">" +
            RenderList("Data sources", widget.DataSources.Select(source => $"{source.Id} · {source.Type} · {source.BindingRef}")) +
            RenderList("ACP actions", widget.AcpActions.Select(action => $"{action.Id} · {action.Capability} · {action.Permission}")) +
            RenderList("APIM bindings", widget.ApimBindings.Select(binding => $"{binding.Method} {binding.Route} · {binding.OperationId}")) +
            "</div>"));
        builder.AppendLine(RenderPanel("render", "Render contract", "Render states and field bindings used by downstream adaptive hosts.",
            "<div class=\"data-grid\">" +
            RenderList("Render states", widget.Render.States.Select(state => $"{state.Id} · {state.Title} · {state.Intent}")) +
            RenderList("Bindings", widget.Render.Bindings.Select(binding => $"{binding.Id}: {binding.SourceId}{binding.FieldPath} -> {binding.Target} ({binding.Format})")) +
            RenderCard("Sample payload", "First declared widget data source sample.", FirstSamplePayload(widget.DataSources)) +
            "</div>"));
        builder.AppendLine(RenderPanel("capabilities", "Capabilities", "Versioned extension contracts for tools, skills, workflows, connectors, plugins, and API surfaces.",
            RenderMetrics([
                ("Kinds", capabilities.Length.ToString()),
                ("Capabilities", widget.Capabilities.Length.ToString()),
                ("Contract major", "1")
            ]) +
            "<div class=\"data-grid\">" +
            string.Join("", capabilities.Select(group => RenderList(
                $"Capabilities · {group.Key}",
                group.Select(capability =>
                    $"{capability.Id} v{capability.ContractVersion} · {capability.Transport} · {capability.Stability} · {(capability.Permissions.Length == 0 ? "no-permissions" : string.Join("/", capability.Permissions))} · {capability.Activation.Mode}")))) +
            "</div>"));
        builder.AppendLine(RenderPanel("validation", "Validation", "Semantic contract diagnostics and package handoff readiness.",
            RenderMetrics([
                ("Status", validation.IsValid ? "Valid" : "Blocked"),
                ("Errors", validation.Issues.Count(issue => issue.Severity == "error").ToString()),
                ("Warnings", validation.Issues.Count(issue => issue.Severity == "warning").ToString())
            ]) +
            RenderIssues(validation.Issues)));
        builder.AppendLine("            </div>");
        builder.AppendLine("            <div id=\"back-face\" class=\"face\" hidden><pre class=\"json-output\" id=\"manifest-output\"></pre></div>");
        builder.AppendLine("          </section>");
        builder.AppendLine("          <aside class=\"sidepane\" aria-label=\"Widget actions\">");
        builder.AppendLine($"            <h3>{(validation.IsValid ? "Package ready" : "Resolve validation issues")}</h3>");
        builder.AppendLine($"            <p class=\"hint\">{(validation.IsValid ? "The project is ready for CLI package handoff." : "Fix all errors before preview package promotion.")}</p>");
        builder.AppendLine("            <div class=\"pane-actions\">");
        builder.AppendLine("              <button class=\"button primary\" data-tab-target=\"validation\" type=\"button\">Review validation</button>");
        builder.AppendLine("              <button class=\"button\" data-tab-target=\"sources\" type=\"button\">Inspect sources</button>");
        builder.AppendLine("              <button class=\"button\" data-tab-target=\"capabilities\" type=\"button\">Inspect capabilities</button>");
        builder.AppendLine("            </div>");
        builder.AppendLine("            <div class=\"pane-section\"><h4>Package facts</h4>");
        builder.AppendLine(RenderFacts([
            ("Package id", project.Package.PackageId),
            ("Preview", project.Package.IncludePreview ? "included" : "excluded"),
            ("Schemas", project.Package.IncludeSchemas ? "included" : "excluded"),
            ("Capability index", project.Package.IncludeCapabilityIndex ? "included" : "excluded")
        ]));
        builder.AppendLine("            </div>");
        builder.AppendLine("          </aside>");
        builder.AppendLine("        </div>");
        builder.AppendLine("        <nav class=\"tabs\" aria-label=\"Widget Studio modes\" role=\"tablist\">");
        builder.AppendLine("          <button class=\"tab\" data-tab=\"overview\" type=\"button\" role=\"tab\" aria-selected=\"true\">Overview</button>");
        builder.AppendLine("          <button class=\"tab\" data-tab=\"sources\" type=\"button\" role=\"tab\" aria-selected=\"false\">Sources</button>");
        builder.AppendLine("          <button class=\"tab\" data-tab=\"render\" type=\"button\" role=\"tab\" aria-selected=\"false\">Render</button>");
        builder.AppendLine("          <button class=\"tab\" data-tab=\"capabilities\" type=\"button\" role=\"tab\" aria-selected=\"false\">Capabilities</button>");
        builder.AppendLine("          <button class=\"tab\" data-tab=\"validation\" type=\"button\" role=\"tab\" aria-selected=\"false\">Validation</button>");
        builder.AppendLine("        </nav>");
        builder.AppendLine("      </section>");
        builder.AppendLine("      <footer class=\"workspace-footer\"><span>Yumlog Widget Studio 0.7.3 · .NET 11</span><span>Static preview · source manifest preserved</span></footer>");
        builder.AppendLine("    </main>");
        builder.AppendLine("  </div>");
        builder.AppendLine($"  <script id=\"widget-manifest\" type=\"application/json\">{SafeJson(project)}</script>");
        builder.AppendLine(Script);
        builder.AppendLine("</body>");
        builder.AppendLine("</html>");

        return builder.ToString();
    }

    private static string RenderPanel(string id, string title, string description, string contents, bool active = false) =>
        $"""
         <section class="workspace-panel" data-panel="{id}"{(active ? "" : " hidden")}>
           <div class="surface-heading"><h3>{Encode(title)}</h3><p>{Encode(description)}</p></div>
           {contents}
         </section>
         """;

    private static string RenderMetrics(IEnumerable<(string Label, string Value)> values) =>
        "<div class=\"metrics\">" + string.Join("", values.Select(value =>
            $"<div class=\"metric\"><span>{Encode(value.Label)}</span><strong>{Encode(value.Value)}</strong></div>")) + "</div>";

    private static string RenderFacts(IEnumerable<(string Label, string Value)> values) =>
        "<dl class=\"facts\">" + string.Join("", values.Select(value =>
            $"<div><dt>{Encode(value.Label)}</dt><dd>{Encode(value.Value)}</dd></div>")) + "</dl>";

    private static string RenderCard(string title, string body, string detail) =>
        $"""
         <article class="data-card">
           <h4>{Encode(title)}</h4>
           <p>{Encode(body)}</p>
           {(string.IsNullOrWhiteSpace(detail) ? "" : $"<code>{Encode(detail)}</code>")}
         </article>
         """;

    private static string RenderList(string title, IEnumerable<string> rows)
    {
        var items = rows.Select(row => $"<li>{Encode(row)}</li>").ToArray();
        return $"""
                <article class="data-card">
                  <h4>{Encode(title)}</h4>
                  <ul>{string.Join("", items)}</ul>
                </article>
                """;
    }

    private static string RenderIssues(IEnumerable<WidgetValidationIssue> issues)
    {
        var rows = issues
            .Select(issue => $"<li class=\"{Encode(issue.Severity)}\"><strong>[{Encode(issue.Severity)}]</strong> {Encode(issue.Path)} · {Encode(issue.Message)}</li>")
            .ToArray();
        return rows.Length == 0
            ? "<article class=\"data-card\"><h4>Validation</h4><p>No validation issues.</p></article>"
            : $"<article class=\"data-card\"><h4>Diagnostics</h4><ul>{string.Join("", rows)}</ul></article>";
    }

    private static string FirstSamplePayload(IEnumerable<WidgetDataSource> sources)
    {
        var sample = sources.FirstOrDefault(source => source.SamplePayload.HasValue)?.SamplePayload;
        return sample.HasValue
            ? JsonSerializer.Serialize(sample.Value, new JsonSerializerOptions { WriteIndented = true })
            : "{}";
    }

    private static string SafeJson(WidgetStudioProject project) =>
        JsonSerializer.Serialize(project, WidgetStudioJson.Options)
            .Replace("<", "\\u003C", StringComparison.Ordinal)
            .Replace(">", "\\u003E", StringComparison.Ordinal)
            .Replace("&", "\\u0026", StringComparison.Ordinal);

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private const string Script = """
        <script>
          const panels = [...document.querySelectorAll("[data-panel]")];
          const tabs = [...document.querySelectorAll(".tab")];
          const manifest = JSON.parse(document.getElementById("widget-manifest").textContent);

          function selectTab(name) {
            panels.forEach(panel => panel.hidden = panel.dataset.panel !== name);
            tabs.forEach(tab => tab.setAttribute("aria-selected", String(tab.dataset.tab === name)));
            document.getElementById("card-title").textContent = name[0].toUpperCase() + name.slice(1);
          }

          tabs.forEach(tab => tab.addEventListener("click", () => selectTab(tab.dataset.tab)));
          document.querySelectorAll("[data-tab-target]").forEach(button =>
            button.addEventListener("click", () => selectTab(button.dataset.tabTarget)));

          document.getElementById("manifest-output").textContent = JSON.stringify(manifest, null, 2);
          document.getElementById("flip-card").addEventListener("click", () => {
            const front = document.getElementById("front-face");
            const back = document.getElementById("back-face");
            const showingJson = back.hidden;
            front.hidden = showingJson;
            back.hidden = !showingJson;
            document.getElementById("flip-card").textContent = showingJson ? "Studio view" : "JSON view";
          });

          document.getElementById("copy-manifest").addEventListener("click", async event => {
            await navigator.clipboard.writeText(JSON.stringify(manifest, null, 2));
            const previous = event.currentTarget.textContent;
            event.currentTarget.textContent = "Copied";
            setTimeout(() => event.currentTarget.textContent = previous, 1200);
          });
        </script>
        """;

    private const string Styles = """
        :root {
          color-scheme: light;
          --cp-bg: #f7f4ef;
          --cp-bg-elevated: #fcfbf8;
          --cp-surface: #ffffff;
          --cp-surface-soft: #f5f5f5;
          --cp-border: #dedede;
          --cp-border-strong: #919191;
          --cp-text: #242424;
          --cp-text-muted: #5c5c5c;
          --cp-text-soft: #6f6f6f;
          --cp-accent: #b11f4b;
          --cp-accent-hover: #9a1a41;
          --cp-accent-soft: rgba(177, 31, 75, 0.08);
          --cp-accent-fg: #ffffff;
          --cp-success: #16a34a;
          --cp-danger: #dc2626;
          --cp-warning: #f59e0b;
          --cp-link: #0078d4;
          --cp-shadow: 0 18px 48px rgba(0, 0, 0, 0.12);
          --cp-overlay: rgba(255, 255, 255, 0.8);
          --cp-panel: rgba(255, 255, 255, 0.86);
          --cp-panel-strong: rgba(255, 255, 255, 0.96);
          --cp-sheen: rgba(255, 255, 255, 0.55);
          --cp-highlight: rgba(177, 31, 75, 0.12);
        }
        html[data-theme="dark"] {
          color-scheme: dark;
          --cp-bg: #3d3b3a;
          --cp-bg-elevated: #343231;
          --cp-surface: #292929;
          --cp-surface-soft: #2e2e2e;
          --cp-border: #474747;
          --cp-border-strong: #5f5f5f;
          --cp-text: #dedede;
          --cp-text-muted: #919191;
          --cp-text-soft: #b0b0b0;
          --cp-accent: #fd8ea1;
          --cp-accent-hover: #fb7b91;
          --cp-accent-soft: rgba(253, 142, 161, 0.14);
          --cp-accent-fg: #1a1a1a;
          --cp-success: #4ade80;
          --cp-danger: #f87171;
          --cp-warning: #fbbf24;
          --cp-link: #4da6ff;
          --cp-shadow: 0 18px 48px rgba(0, 0, 0, 0.32);
          --cp-overlay: rgba(41, 41, 41, 0.88);
          --cp-panel: rgba(41, 41, 41, 0.72);
          --cp-panel-strong: rgba(41, 41, 41, 0.96);
          --cp-sheen: rgba(255, 255, 255, 0.04);
          --cp-highlight: rgba(253, 142, 161, 0.12);
        }
        *, *::before, *::after { box-sizing: border-box; }
        body { margin: 0; min-width: 320px; min-height: 100vh; background: var(--cp-bg); color: var(--cp-text); font-family: "Segoe UI", Aptos, Calibri, -apple-system, BlinkMacSystemFont, sans-serif; }
        button { font: inherit; cursor: pointer; }
        h1, h2, h3, h4, p { margin: 0; }
        code, pre { font-family: Consolas, "Courier New", Courier, monospace; }
        [hidden] { display: none !important; }
        .app-header { height: 44px; display: flex; align-items: center; justify-content: space-between; padding: 0 14px; border-bottom: 1px solid var(--cp-border); background: var(--cp-bg-elevated); }
        .brand { display: flex; align-items: center; gap: 9px; font-size: 14px; font-weight: 700; }
        .brand small { color: var(--cp-text-muted); font-weight: 500; }
        .brand-mark { display: grid; place-items: center; width: 26px; height: 26px; border-radius: 0.625rem; background: var(--cp-accent); color: var(--cp-accent-fg); font-size: 12px; }
        .header-actions { display: flex; gap: 8px; }
        .button { min-height: 32px; padding: 6px 12px; border: 1px solid var(--cp-border-strong); border-radius: 0.625rem; background: var(--cp-surface); color: var(--cp-text); font-size: 12px; font-weight: 650; }
        .button:hover { background: var(--cp-surface-soft); }
        .button.primary { border-color: var(--cp-accent); background: var(--cp-accent); color: var(--cp-accent-fg); }
        .app-body { display: grid; grid-template-columns: 232px minmax(0, 1fr); min-height: calc(100vh - 44px); }
        .library { display: flex; flex-direction: column; padding: 20px 14px 14px; border-right: 1px solid var(--cp-border); background: var(--cp-panel); }
        .workspace-kicker, .sidebar-section h2 { margin-bottom: 9px; color: var(--cp-text-soft); font-size: 10px; font-weight: 750; letter-spacing: .08em; text-transform: uppercase; }
        .workspace-card { display: flex; align-items: center; gap: 10px; padding: 10px; border: 1px solid var(--cp-border); border-radius: 0.625rem; background: var(--cp-surface); }
        .workspace-mark { display: grid; place-items: center; width: 38px; height: 38px; border-radius: 0.625rem; background: var(--cp-accent-soft); color: var(--cp-accent); font-size: 10px; font-weight: 800; }
        .workspace-card strong, .workspace-card small { display: block; }
        .workspace-card strong { font-size: 12px; }
        .workspace-card small { margin-top: 3px; color: var(--cp-text-muted); font-size: 10px; }
        .sidebar-section { display: grid; gap: 8px; margin-top: 22px; }
        .rail-link { padding: 8px 0; border: 0; border-bottom: 1px solid var(--cp-border); background: transparent; color: var(--cp-text); text-align: left; font-size: 12px; }
        .facts { margin: 0; }
        .facts div { display: flex; justify-content: space-between; gap: 12px; padding: 7px 0; border-bottom: 1px solid var(--cp-border); font-size: 11px; }
        .facts dt { color: var(--cp-text-muted); }
        .facts dd { max-width: 125px; margin: 0; overflow-wrap: anywhere; text-align: right; }
        .library-footer { display: grid; gap: 8px; margin-top: auto; font-size: 11px; }
        .local-status { display: flex; align-items: center; gap: 7px; color: var(--cp-success); }
        .local-status > span, .status-dot { width: 7px; height: 7px; border-radius: 50%; background: var(--cp-success); }
        .status-dot.warning { background: var(--cp-warning); }
        .muted { color: var(--cp-text-muted); }
        main { min-width: 0; padding: 22px 28px 10px; }
        .workspace-header { max-width: 1480px; margin: 0 auto 18px; display: flex; align-items: center; justify-content: space-between; gap: 16px; }
        .workspace-heading { min-width: 0; }
        .workspace-heading h1 { overflow: hidden; font-size: clamp(26px, 3vw, 38px); line-height: 1.08; letter-spacing: -.035em; text-overflow: ellipsis; white-space: nowrap; }
        .workspace-heading p { margin-top: 6px; color: var(--cp-text-muted); font-size: 12px; }
        .connection-status { display: flex; align-items: center; gap: 8px; color: var(--cp-text-muted); font-size: 12px; }
        .agent-card { max-width: 1480px; margin: 0 auto; overflow: hidden; border: 1px solid var(--cp-border); border-radius: 16px; background: var(--cp-panel-strong); box-shadow: var(--cp-shadow); }
        .card-header { min-height: 54px; padding: 10px 14px; display: flex; align-items: center; justify-content: space-between; border-bottom: 1px solid var(--cp-border); }
        .card-identity { display: flex; align-items: center; gap: 8px; }
        .card-identity h2 { font-size: 15px; }
        .card-glyph { color: var(--cp-accent); }
        .badge { padding: 5px 8px; border-radius: 0.625rem; background: var(--cp-accent-soft); color: var(--cp-accent); font-size: 10px; font-weight: 700; text-transform: uppercase; }
        .card-body { display: grid; grid-template-columns: minmax(0, 1fr) 286px; min-height: 510px; }
        .faces { min-width: 0; background: var(--cp-bg-elevated); }
        .face { height: 100%; padding: 18px; }
        .workspace-panel { display: grid; min-height: 474px; align-content: start; gap: 14px; }
        .surface-heading h3 { font-size: 18px; }
        .surface-heading p { margin-top: 5px; color: var(--cp-text-muted); font-size: 12px; }
        .metrics { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 10px; }
        .metric, .data-card { border: 1px solid var(--cp-border); border-radius: 16px; background: var(--cp-surface); }
        .metric { padding: 14px; }
        .metric span { display: block; color: var(--cp-text-muted); font-size: 10px; text-transform: uppercase; }
        .metric strong { display: block; margin-top: 8px; overflow-wrap: anywhere; font-size: clamp(16px, 2vw, 24px); }
        .data-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(220px, 1fr)); gap: 10px; }
        .data-card { min-width: 0; padding: 14px; }
        .data-card h4 { margin-bottom: 8px; font-size: 13px; }
        .data-card p, .data-card li { color: var(--cp-text-muted); font-size: 11px; line-height: 1.5; }
        .data-card ul { margin: 0; padding-left: 18px; }
        .data-card code { display: block; margin-top: 10px; color: var(--cp-link); font-size: 10px; overflow-wrap: anywhere; }
        .data-card .warning { color: var(--cp-warning); }
        .data-card .error { color: var(--cp-danger); }
        .sidepane { min-width: 0; padding: 18px; overflow: auto; border-left: 1px solid var(--cp-border); background: var(--cp-panel); }
        .sidepane h3 { font-size: 15px; }
        .hint { margin-top: 7px; color: var(--cp-text-muted); font-size: 12px; line-height: 1.5; }
        .pane-actions { display: grid; gap: 8px; margin: 16px 0; }
        .pane-section { margin-top: 18px; padding-top: 14px; border-top: 1px solid var(--cp-border); }
        .pane-section h4 { margin-bottom: 8px; color: var(--cp-text-muted); font-size: 11px; text-transform: uppercase; }
        .json-output { min-height: 474px; margin: 0; padding: 14px; overflow: auto; border: 1px solid var(--cp-border); border-radius: 0.625rem; background: var(--cp-surface); color: var(--cp-text); font-size: 11px; line-height: 1.55; white-space: pre-wrap; }
        .tabs { display: flex; gap: 4px; padding: 6px 8px; overflow-x: auto; border-top: 1px solid var(--cp-border); background: var(--cp-surface-soft); }
        .tab { flex: 1 0 auto; min-height: 48px; padding: 6px 12px; border: 1px solid transparent; border-radius: 0.625rem; background: transparent; color: var(--cp-text-muted); font-size: 11px; font-weight: 650; }
        .tab[aria-selected="true"] { border-color: var(--cp-accent); background: var(--cp-highlight); color: var(--cp-accent); }
        .workspace-footer { max-width: 1480px; min-height: 36px; margin: 0 auto; padding: 10px 2px 0; display: flex; justify-content: space-between; color: var(--cp-text-soft); font-size: 10px; }
        button:focus-visible { outline: 2px solid var(--cp-accent); outline-offset: 2px; }
        @media (max-width: 900px) {
          .app-body { grid-template-columns: 1fr; }
          .library { display: none; }
          main { padding: 18px 14px 8px; }
          .card-body { grid-template-columns: 1fr; }
          .sidepane { border-top: 1px solid var(--cp-border); border-left: 0; }
        }
        @media (max-width: 620px) {
          .brand small, .header-actions .button:first-child { display: none; }
          .metrics { grid-template-columns: 1fr; }
          .connection-status { display: none; }
        }
        """;
}
