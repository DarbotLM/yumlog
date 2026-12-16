namespace Yumlog.WidgetStudio.Rendering

open System
open System.Net
open System.Text.Json
open Yumlog.WidgetStudio.Domain
open Yumlog.WidgetStudio.Validation

module private StudioPreview =
    let encode (value: string) = WebUtility.HtmlEncode(if obj.ReferenceEquals(value, null) then "" else value)

    let facts values =
        let items = values |> Seq.map (fun (label, value) -> $"<div><dt>{encode label}</dt><dd>{encode value}</dd></div>") |> String.concat ""
        $"<dl class=\"facts\">{items}</dl>"

    let metrics values =
        let items = values |> Seq.map (fun (label, value) -> $"<div class=\"metric\"><span>{encode label}</span><strong>{encode value}</strong></div>") |> String.concat ""
        $"<div class=\"metrics\">{items}</div>"

    let card title body =
        $"<article class=\"data-card\"><h4>{encode title}</h4>{body}</article>"

    let listing title rows =
        let items = rows |> Seq.map (fun row -> $"<li>{encode row}</li>") |> String.concat ""
        card title (if items = "" then "<p>None</p>" else $"<ul>{items}</ul>")

    let styles = """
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
body { overflow-wrap: anywhere; margin: 0; min-width: 320px; min-height: 100vh; background: var(--cp-bg); color: var(--cp-text); font-family: "Segoe UI", Aptos, Calibri, -apple-system, BlinkMacSystemFont, sans-serif; }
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
  .brand small { display: none; }
  .metrics, .data-grid { grid-template-columns: 1fr; }
  .app-header, .workspace-footer { height: auto; padding: 8px; flex-wrap: wrap; gap: 8px; }
  .connection-status { display: none; }
}
"""

    let controls = """
<script>
  const panels = [...document.querySelectorAll("[data-panel]")];
  const tabs = [...document.querySelectorAll(".tab")];
  const manifest = JSON.parse(document.getElementById("widget-manifest").textContent);

  function selectTab(name) {
    document.getElementById("front-face").hidden = false;
    document.getElementById("back-face").hidden = true;
    document.getElementById("flip-card").textContent = "JSON view";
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
    const button = event.currentTarget;
    try {
      await navigator.clipboard.writeText(document.getElementById("manifest-output").textContent);
      button.textContent = "Copied";
    } catch {
      if (document.getElementById("back-face").hidden) document.getElementById("flip-card").click();
      button.textContent = "Copy from JSON view";
    }
    setTimeout(() => button.textContent = "Copy manifest", 1500);
  });
</script>
"""

    let theme = """
<script>
  (() => {
    const param = new URLSearchParams(window.location.search).get("clawpilotTheme");
    const theme =
      param || (window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light");
    document.documentElement.setAttribute("data-theme", theme);
  })();
</script>
"""

open StudioPreview

[<AbstractClass; Sealed>]
type WidgetPreviewRenderer =
    static member Render(project: WidgetStudioProject) =
        let project = WidgetStudioModelNormalization.normalizeProject project
        WidgetPreviewRenderer.Render(project, WidgetStudioValidator.Validate(project))

    static member Render(project: WidgetStudioProject, report: WidgetValidationReport) =
        let project = WidgetStudioModelNormalization.normalizeProject project
        let widget = project.Widget
        let package = project.Package
        let cadence = widget.RefreshCadence
        let status = if report.IsValid then "Package ready" else "Validation blocked"
        let state = if report.IsValid then "" else "warning"
        let countIssues severity = report.Issues |> Array.filter (fun issue -> issue.Severity = severity) |> Array.length |> string
        let included flag = if flag then "included" else "excluded"

        let projectFacts =
            facts [ "Widget", widget.Id; "Schema", project.SchemaVersion; "Version", project.Version
                    "Layout", widget.Render.Layout; "Kind", widget.Kind ]

        let packageFacts =
            facts [ "Package ID", package.PackageId; "Preview", included package.IncludePreview
                    "Schemas", included package.IncludeSchemas; "Capability index", included package.IncludeCapabilityIndex ]

        let sample =
            match widget.DataSources |> Array.tryFind (fun source -> source.SamplePayload.HasValue) with
            | Some source -> JsonSerializer.Serialize(source.SamplePayload.Value, JsonSerializerOptions(WriteIndented = true))
            | None -> "{}"

        let groups =
            widget.Capabilities
            |> Seq.groupBy (fun capability -> capability.Kind.ToUpperInvariant())
            |> Seq.sortBy fst
            |> Seq.toArray

        let capabilityCards =
            if groups.Length = 0 then
                card "Capabilities" "<p>No capability contracts declared.</p>"
            else
                groups
                |> Seq.map (fun (_, group) ->
                    let kind = (Seq.head group).Kind
                    group
                    |> Seq.map (fun cap ->
                        let permissions = if cap.Permissions.Length = 0 then "no permissions" else String.Join("/", cap.Permissions)
                        $"{cap.Id} v{cap.ContractVersion} · {cap.Transport} · {cap.Stability} · {permissions} · {cap.Activation.Mode}")
                    |> listing $"Capabilities · {kind}")
                |> String.concat ""

        let diagnostics =
            if report.Issues.Length = 0 then card "Validation" "<p>No validation issues.</p>"
            else
                report.Issues
                |> Seq.map (fun issue -> $"[{issue.Severity}] {issue.Path} · {issue.Message}")
                |> listing "Diagnostics"

        let panels =
            [ "overview", "Overview", "Widget contract and package status",
              metrics [ "Data sources", string widget.DataSources.Length; "APIM bindings", string widget.ApimBindings.Length; "Capabilities", string widget.Capabilities.Length ],
              [ card "Widget contract" $"<p>{encode widget.Description}</p><code>{encode widget.Id}</code>"
                card "Package" $"<p>{encode package.Format}</p><code>{encode package.PackageId}</code>"
                card "Refresh cadence" $"<p>{encode cadence.Mode} · {cadence.IntervalSeconds}s interval · stale after {cadence.StaleAfterSeconds}s</p>" ]

              "sources", "Sources", "Inputs, ACP actions and APIM operations",
              metrics [ "ACP actions", string widget.AcpActions.Length; "Bindings", string widget.Render.Bindings.Length; "Tags", string widget.Tags.Length ],
              [ listing "Data sources" (widget.DataSources |> Seq.map (fun source -> $"{source.Id} · {source.Type} · {source.BindingRef}"))
                listing "ACP actions" (widget.AcpActions |> Seq.map (fun action -> $"{action.Id} · {action.Capability} · {action.Permission}"))
                listing "APIM bindings" (widget.ApimBindings |> Seq.map (fun binding -> $"{binding.Method} {binding.Route} · {binding.OperationId}")) ]

              "render", "Render", "Display states, field bindings and sample data", "",
              [ listing "Render states" (widget.Render.States |> Seq.map (fun s -> $"{s.Id} · {s.Title} · {s.Intent}"))
                listing "Bindings" (widget.Render.Bindings |> Seq.map (fun b -> $"{b.Id}: {b.SourceId}{b.FieldPath} -> {b.Target} ({b.Format})"))
                card "Sample payload" $"<pre style=\"white-space:pre-wrap\">{encode sample}</pre>" ]

              "capabilities", "Capabilities", "Versioned extension contracts",
              metrics [ "Kinds", string groups.Length; "Capabilities", string widget.Capabilities.Length; "Contract major", string WidgetCapabilityContract.SupportedContractMajor ],
              [ capabilityCards ]

              "validation", "Validation", "Diagnostics and readiness for export",
              metrics [ "Status", status; "Errors", countIssues "error"; "Warnings", countIssues "warning" ],
              [ diagnostics ] ]

        let renderEach render = panels |> List.map render |> String.concat Environment.NewLine
        let rail = renderEach (fun (id, label, _, _, _) -> $"<button class=\"rail-link\" data-tab-target=\"{id}\" type=\"button\">{label}</button>")
        let tabs =
            renderEach (fun (id, label, _, _, _) ->
                let selected = if id = "overview" then "true" else "false"
                $"<button class=\"tab\" data-tab=\"{id}\" type=\"button\" role=\"tab\" aria-controls=\"panel-{id}\" aria-selected=\"{selected}\">{label}</button>")
        let content =
            renderEach (fun (id, label, description, summary, cards) ->
                let hidden = if id = "overview" then "" else " hidden"
                let body = String.concat Environment.NewLine cards
                $"""<section class="workspace-panel" role="tabpanel" aria-label="{label}" id="panel-{id}" data-panel="{id}"{hidden}>
  <div class="surface-heading"><h3>{label}</h3><p>{description}</p></div>
  {summary}<div class="data-grid">{body}</div>
</section>""")

        // Never allow a value from the manifest to terminate the inert JSON block.
        let manifest = JsonSerializer.Serialize(project, WidgetStudioJson.Options).Replace("<", "\\u003C")
        $"""<!doctype html>
<html lang="en" data-theme="dark">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>{encode widget.DisplayName} · Widget Studio</title>
  {theme}
  <style>{styles}</style>
</head>
<body>
<header class="app-header">
  <div class="brand"><span class="brand-mark" aria-hidden="true">Y</span><span>Yumlog Studio <small>Widget Studio</small></span></div>
  <div class="header-actions">
    <button id="flip-card" class="button" type="button">JSON view</button>
    <button id="copy-manifest" class="button primary" type="button">Copy manifest</button>
  </div>
</header>
<div class="app-body">
  <aside class="library" aria-label="Widget Studio workspace">
    <div class="workspace-kicker">Workspace</div>
    <div class="workspace-card"><span class="workspace-mark" aria-hidden="true">WS</span>
      <span><strong>{encode project.Name}</strong><small>{encode project.ProjectId}</small></span>
    </div>
    <section class="sidebar-section"><h2>Project</h2>{projectFacts}</section>
    <section class="sidebar-section"><h2>Modes</h2>{rail}</section>
    <div class="library-footer"><span class="local-status">{status}</span><span class="muted">Static preview · no endpoint calls</span></div>
  </aside>
  <main>
    <header class="workspace-header">
      <div class="workspace-heading"><h1>{encode widget.DisplayName}</h1><p>{encode widget.Description}</p></div>
      <div class="connection-status"><span class="status-dot {state}" aria-hidden="true"></span>{report.Issues.Length} issue(s)</div>
    </header>
    <section class="agent-card">
      <header class="card-header">
        <div class="card-identity"><span class="card-glyph" aria-hidden="true">◇</span><h2 id="card-title">Overview</h2></div>
        <span class="badge">{encode widget.Render.Theme} · {encode cadence.Mode}</span>
      </header>
      <div class="card-body">
        <section class="faces">
          <div id="front-face" class="face" data-capability-count="{widget.Capabilities.Length}">{content}</div>
          <div id="back-face" class="face" hidden><pre class="json-output" id="manifest-output"></pre></div>
        </section>
        <aside class="sidepane" aria-label="Widget actions">
          <h3>{status}</h3>
          <div class="pane-actions">
            <button class="button primary" data-tab-target="validation" type="button">Review validation</button>
            <button class="button" data-tab-target="sources" type="button">Inspect sources</button>
            <button class="button" data-tab-target="capabilities" type="button">Inspect capabilities</button>
          </div>
          <div class="pane-section"><h4>Package facts</h4>{packageFacts}</div>
        </aside>
      </div>
      <nav class="tabs" aria-label="Widget Studio modes" role="tablist">{tabs}</nav>
    </section>
    <footer class="workspace-footer"><span>Yumlog Widget Studio {encode WidgetStudioBuild.ProductVersion}</span><span>Static preview</span></footer>
  </main>
</div>
<script id="widget-manifest" type="application/json">{manifest}</script>
{controls}
</body>
</html>
"""
