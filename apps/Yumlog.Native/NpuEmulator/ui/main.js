const $ = (selector) => document.querySelector(selector);
const $$ = (selector) => [...document.querySelectorAll(selector)];
const apiKey = $("#api-key");
const operationNames = {
  state: "yumlog.npu.state",
  ensure: "yumlog.npu.ensureReady",
  probe: "yumlog.npu.probe",
  models: "yumlog.npu.models",
  traces: "yumlog.npu.traces",
  recognize: "yumlog.npu.recognize",
  features: "yumlog.npu.features"
};

const state = {
  tab: "runtime",
  runtime: null,
  models: [],
  traces: [],
  recognition: null,
  providers: {},
  diagnostics: null
};

apiKey.value = sessionStorage.getItem("yumlog-npu-api-key") ?? "";
apiKey.addEventListener("change", () => sessionStorage.setItem("yumlog-npu-api-key", apiKey.value));

async function invoke(operation, argumentsValue = {}) {
  const headers = { Accept: "application/json", "Content-Type": "application/json" };
  if (apiKey.value) headers.Authorization = `Bearer ${apiKey.value}`;
  const requestId = crypto.randomUUID();
  const response = await fetch("/mcp", {
    method: "POST",
    headers,
    body: JSON.stringify({
      jsonrpc: "2.0",
      id: requestId,
      method: "tools/call",
      params: { name: operationNames[operation], arguments: argumentsValue }
    })
  });
  const body = await response.json();
  if (!response.ok || body.error) throw new Error(body.error?.message ?? `${response.status} ${response.statusText}`);
  if (body.result?.isError) throw new Error(body.result.content?.[0]?.text ?? "Yumlog APIM operation failed.");
  return JSON.parse(body.result.content[0].text);
}

function message(text, error = false) {
  const node = $("#pane-message");
  node.textContent = text;
  node.style.color = error ? "var(--cp-danger)" : "var(--cp-text-muted)";
  $("#footer-status").textContent = text;
}

function json(value) {
  return JSON.stringify(value ?? {}, null, 2);
}

function card(title, copy, detail) {
  const node = document.createElement("article");
  node.className = "data-card";
  const heading = document.createElement("h4");
  const body = document.createElement("p");
  heading.textContent = title;
  body.textContent = copy;
  node.append(heading, body);
  if (detail) {
    const code = document.createElement("code");
    code.textContent = detail;
    node.append(code);
  }
  return node;
}

function heading(title, copy) {
  const node = document.createElement("div");
  node.className = "surface-heading";
  const h = document.createElement("h3");
  const p = document.createElement("p");
  h.textContent = title;
  p.textContent = copy;
  node.append(h, p);
  return node;
}

function metric(label, value) {
  const node = document.createElement("div");
  node.className = "metric";
  const span = document.createElement("span");
  const strong = document.createElement("strong");
  span.textContent = label;
  strong.textContent = value ?? "Unknown";
  node.append(span, strong);
  return node;
}

function metrics(values) {
  const node = document.createElement("div");
  node.className = "metrics";
  node.append(...values.map(([label, value]) => metric(label, value)));
  return node;
}

function setFacts(values) {
  const root = $("#runtime-facts");
  root.replaceChildren(...values.map(([term, value]) => {
    const row = document.createElement("div");
    const dt = document.createElement("dt");
    const dd = document.createElement("dd");
    dt.textContent = term;
    dd.textContent = value ?? "Unknown";
    row.append(dt, dd);
    return row;
  }));
}

function render() {
  const root = $("#workspace-surface");
  $("#card-title").textContent = state.tab[0].toUpperCase() + state.tab.slice(1);
  $$(".tab").forEach((tab) => tab.setAttribute("aria-selected", String(tab.dataset.tab === state.tab)));

  if (state.tab === "runtime") {
    root.replaceChildren(
      heading("TextRecognizer runtime", "The APIM-owned readiness, provisioning, and container state for the emulated NPU target."),
      metrics([
        ["Feature state", state.runtime?.state],
        ["Provisioning", state.runtime?.provisioningStatus],
        ["Target", state.runtime?.target]
      ]),
      card("Worker image", state.runtime?.detail ?? "No runtime detail is available.", state.runtime?.workerImage ?? ""),
      card("Unified service", "The runtime is embedded in Yumlog.Native and exposed through the same port as MCP, Activity, and provider facades.", "http://127.0.0.1:5118")
    );
    setFacts([
      ["State", state.runtime?.state],
      ["Worker", state.runtime?.workerImage],
      ["Models", state.models.length],
      ["Trace records", state.traces.length]
    ]);
  } else if (state.tab === "models") {
    root.replaceChildren(
      heading("Model inventory", "Models registered for the CPU-backed NPU emulation contract."),
      metrics([["Models", state.models.length], ["Ready", state.models.filter((item) => item.status === "Ready").length], ["Target", "npu-emulated-cpu"]]),
      Object.assign(document.createElement("div"), { className: "data-grid" })
    );
    const grid = root.lastElementChild;
    state.models.forEach((item) => grid.append(card(item.id, `${item.role} · ${item.status}`, `${item.target} · ${item.workerImage}`)));
  } else if (state.tab === "recognition") {
    root.replaceChildren(
      heading("Recognition contract", "Run the emulator contract against an image inside an allowed APIM root."),
      metrics([
        ["Provider", state.recognition?.provider ?? "Not run"],
        ["Available", String(state.recognition?.isAvailable ?? false)],
        ["Trace", state.recognition?.traceId ?? "None"]
      ]),
      card("Result", state.recognition?.message ?? "Enter an allowed image path in the action pane and run the recognition contract.", state.recognition?.text || "")
    );
    setFacts([
      ["Mode", "npu-emulated-cpu"],
      ["Trace", "enabled"],
      ["Image root", "Protocols:AllowedRoots"]
    ]);
  } else if (state.tab === "traces") {
    root.replaceChildren(
      heading("Trace journal", "Readiness and recognition attempts retained by the APIM-owned emulator."),
      metrics([["Trace records", state.traces.length], ["Latest kind", state.traces.at(-1)?.kind ?? "None"], ["Latest state", state.traces.at(-1)?.state ?? "Unknown"]])
    );
    const grid = document.createElement("div");
    grid.className = "data-grid";
    state.traces.slice().reverse().forEach((trace) => grid.append(card(trace.kind, trace.detail, trace.imagePath || trace.id)));
    root.append(grid);
  } else if (state.tab === "providers") {
    root.replaceChildren(
      heading("Provider roots", "Loopback providers are mounted beneath the same Yumlog APIM origin."),
      metrics([["Ollama", state.providers.ollama?.root ?? "/ollama"], ["OmniParser", state.providers.omniparser?.root ?? "/omniparser"], ["Foundry", state.providers.foundry_local?.root ?? "/foundry_local"]])
    );
    const grid = document.createElement("div");
    grid.className = "data-grid";
    Object.values(state.providers).forEach((provider) => grid.append(card(provider.provider, `APIM root ${provider.root}`, provider.upstream)));
    root.append(grid);
  } else {
    root.replaceChildren(
      heading("Activity protocol", "A message Activity dispatches a registered Yumlog operation through the same host."),
      card("Message shape", "Use channelData.operation and channelData.arguments to select a registered operation.", "/activity"),
      card("Reply shape", "The host replies with an Activity message and the complete operation result in channelData.result.")
    );
  }

  $("#json-output").textContent = json({
    tab: state.tab,
    runtime: state.runtime,
    models: state.models,
    traces: state.traces,
    recognition: state.recognition,
    providers: state.providers
  });
}

async function fetchProvider(name) {
  const response = await fetch(`/${name}`);
  if (!response.ok) throw new Error(`${name} root returned HTTP ${response.status}.`);
  state.providers[name] = await response.json();
}

async function refreshAll(quiet = false) {
  try {
    const [runtime, models, traces] = await Promise.all([
      invoke("state"),
      invoke("models"),
      invoke("traces")
    ]);
    state.runtime = runtime;
    state.models = models;
    state.traces = traces;
    await Promise.all(["ollama", "omniparser", "foundry_local"].map(fetchProvider));

    $("#sidebar-state").textContent = runtime.state;
    $("#sidebar-worker").textContent = runtime.provisioningStatus;
    $("#sidebar-model-count").textContent = String(models.length);
    $("#sidebar-trace-count").textContent = String(traces.length);
    $("#connection-label").textContent = "Connected";
    $("#footer-status").textContent = "Stateless MCP connected";
    render();
    if (!quiet) message("Runtime state refreshed.");
  } catch (error) {
    $("#connection-label").textContent = "Unavailable";
    message(error.message, true);
  }
}

async function runAction(operation, argumentsValue, success) {
  try {
    message("Running…");
    const result = await invoke(operation, argumentsValue);
    if (operation === "state" || operation === "ensure" || operation === "probe") state.runtime = operation === "probe" ? state.runtime : result;
    if (operation === "recognize") state.recognition = result;
    message(success);
    await refreshAll(true);
  } catch (error) {
    message(error.message, true);
  }
}

$("#refresh-all").addEventListener("click", () => refreshAll());
$("#sidebar-probe").addEventListener("click", () => refreshAll());
$("#refresh-state").addEventListener("click", () => refreshAll());
$("#probe-runtime").addEventListener("click", () => runAction("probe", {}, "Container runtime probe completed."));
$("#ensure-ready").addEventListener("click", () => runAction("ensure", {}, "NPU provisioning state updated."));
$("#recognize").addEventListener("click", () => {
  const imagePath = $("#image-path").value.trim();
  if (!imagePath) {
    message("Enter an image path inside Protocols:AllowedRoots.", true);
    return;
  }
  runAction("recognize", { imagePath, mode: "npu-emulated-cpu", trace: true }, "Recognition contract completed.");
});

$$(".tab").forEach((tab) => tab.addEventListener("click", () => {
  state.tab = tab.dataset.tab;
  render();
}));

$$(".provider-link").forEach((button) => button.addEventListener("click", () => {
  state.tab = "providers";
  render();
  window.open(`/${button.dataset.provider}`, "_blank", "noopener");
}));

$("#flip-card").addEventListener("click", () => {
  const front = $("#front-face");
  const back = $("#back-face");
  const showingJson = back.hidden;
  front.hidden = showingJson;
  back.hidden = !showingJson;
  $("#flip-card").textContent = showingJson ? "Studio view" : "JSON view";
});

$("#open-diagnostics").addEventListener("click", async () => {
  try {
    const [health, version, protocols] = await Promise.all([
      fetch("/health").then((response) => response.json()),
      fetch("/version").then((response) => response.json()),
      fetch("/protocols", { headers: apiKey.value ? { Authorization: `Bearer ${apiKey.value}` } : {} }).then((response) => response.json())
    ]);
    state.diagnostics = { health, version, protocols };
    $("#diagnostics-output").textContent = json(state.diagnostics);
    $("#diagnostics-dialog").showModal();
  } catch (error) {
    message(error.message, true);
  }
});
$("#close-diagnostics").addEventListener("click", () => $("#diagnostics-dialog").close());
$("#open-npu-docs").addEventListener("click", () => window.open("/protocols", "_blank", "noopener"));

refreshAll(true);
