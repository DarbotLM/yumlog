"use strict";

const $ = id => document.getElementById(id);
const bridge = window.chrome?.webview;
const media = id => "https://yumlog-media.local/" + encodeURIComponent(id);
const tabIcons = { video: "\uE714", screenshot: "\uE722", audio: "\uE767", transcript: "\uE8A5",
  agents: "\uE716", voices: "\uE720", insights: "\uE9D9", bitcube: "\uE9F9", harvest: "\uE7B8", settings: "\uE713", library: "\uE8F1" };
const outputLabels = { clip: "Clip", screenshot: "Screenshot", frame: "Frame", audio: "Audio", spectrogram: "Spectrogram",
  transcript: "Transcript", imageText: "Image text", voice: "Narration", ocr: "Visual analysis", runbook: "MDKG runbook", timedMetadata: "Timed metadata", atomicLibrary: "Atomic library", semanticReport: "Semantic report", bitdot: "Bitdot layers", bitcube: "Bitcube", bitcubeCube: "Bitcube document", bitcubePng: "Bitcube preview", document: "Source document", schema: "Atomic card schema", agentCard: "AgentCard 3.1",
  agentVoice: "Speaker excerpts", agentVoices: "Agent Voices timeline", systemSpecs: "System specs tags",
  wingenImage: "wingen.image analysis", visionDescription: "Image description", visionTags: "Vision evidence tags",
  bitdotAtlas: "Bitdot atlas", atlasOverlay: "Transparent UI atlas", uiContext: "UI reconstruction context", confidenceReview: "Confidence-source review" };
const backLabels = { video: "Video inputs and clips", screenshot: "Screenshot inputs and frames",
  audio: "Audio outputs", transcript: "Transcript sources", agents: "Agent capabilities", voices: "Agent Voices and narration",
  insights: "Analysis outputs", bitcube: "Source bitcube", harvest: "Harvest and delivery", settings: "Workspace settings", library: "Atomic widget schemas" };
const busyLabels = { import: "Opening recordings…", record: "Recording the desktop…", clip: "Exporting clip…",
  scenes: "Finding scene changes…", transcribe: "Transcribing audio locally…", bundle: "Building Paperboy bundle…",
  loadOcr: "Loading the Windows AI OCR model…", spectrogram: "Generating spectrogram…", decimate: "Analyzing the selected source locally…", importAnalysis: "Verifying and importing analysis…", library: "Loading atomic library…", attachDocument: "Distilling document fields…",
  detectAgentVoices: "Detecting speaker turns and exporting voice previews…", agentVoices: "Loading Agent Voices…",
  genAudioSpeak: "Rendering narration with gen-audio…", genAudioTranscribe: "Transcribing with gen-audio VibeVoice…",
  systemSpecs: "Opening Settings > System > About and tagging the system specs…", bitcube: "Building the selected source’s bitcube…",
  refreshLibraries: "Scanning connected library folders…", selectLibraryAsset: "Selecting library source…",
  selectPhoto: "Selecting screenshot source…", selectImageArtifact: "Selecting image output…",
  decimateLibrary: "Analyzing a bounded library batch locally…", windowsTask: "Opening the requested Windows tool…",
  visionStatus: "Checking Windows AI and local vision providers…", provisionVision: "Requesting Windows AI model provisioning…",
  analyzeImage: "Analyzing image, OmniParser observations and local confidence review…",
  harvestWorkspace: "Harvesting the configured workspace folder locally…",
  npuStatus: "Checking the NPU-emulated CPU runtime…",
  npuRecognize: "Running NPU-emulated CPU OCR…" };

let state = { videos: [], selectedId: "", selectedProjectId: "", projects: [], workspacePath: "", tabs: [], artifacts: [], settings: { cardSize: "studio" }, paperboy: null };
let active = "screenshot";
let workspaceLayer = "studio";
let npuReadiness = null;
let npuRecognition = null;
let flipped = false;
let request = 0;
let pending = false;
let deferredTabLoad = false;
let selectedOutput = "";
let clipPreview = "";
let stageKey = "";
let voices = [];
let capabilities = [];
let agentVoiceManifest = null;
let agentVoiceError = "";
let agentVoiceRevision = 0;
let voiceSlice = null;
const agentVoiceFlips = new Set();
const agentVoicePages = new Map();
let atomicLibrary = null;
let libraryRevision = 0;
let bitcubeAsset = null;
let bitcubeRevision = 0;
let photoQuery = "";
let photoPage = 0;
let selectedPhoto = "";
let previewPhoto = "";
let photoSort = "newest";
let photoSearchResults = null;
let photoSearchQuery = "";
const photoFlips = new Set();
let profileWslDraft = "";
let atomicQuery = "";
let atomicModality = "all";
let atomicPage = 0;
let connectedLibraryId = "";
let assetQuery = "";
let assetPage = 0;
let connectedRevision = 0;
const libraryBatches = new Map();
const atomicFlips = new Set();
const responses = new Map();
const drafts = new Map();
const cursors = new Map();
const previews = new Map();
let imagePreviewSequence = 0;
let imageVisionStatus = null;
let harvestResult = null;
let localToolDetection = null;
const settingsDefinitions = [
  ["Workspace", [
    ["outputDirectory", "Output directory"], ["screenshotDirectory", "Screenshot photo directory"],
    ["dlmLibRoot", "Distributed language model library (dlm-lib)"]
  ]],
  ["Capture and recording", [
    ["ffmpegPath", "FFmpeg executable"], ["whisperPath", "whisper.cpp executable"], ["whisperModel", "Whisper model file"]
  ]],
  ["Audio and narration", [
    ["genAudioPython", "gen-audio Python executable"], ["genAudioRoot", "gen-audio checkout folder"],
    ["genAudioEngine", "gen-audio engine"], ["genAudioVoice", "gen-audio voice"],
    ["vibeVoiceModel", "VibeVoice ASR checkpoint"]
  ]],
  ["Image and vision", [
    ["imageAnalysisMode", "Image analysis mode"], ["omniParserEndpoint", "OmniParser endpoint"],
    ["localVisionEndpoint", "Local vision endpoint"], ["visionModel", "Local vision model"]
  ]],
  ["Native services", [
    ["bitNetEndpoint", "BitNet APIM endpoint"], ["wingenEndpoint", "Wingen APIM endpoint"]
  ]]
];

const source = (snapshot = state) => {
  const recording = (snapshot.videos || []).find(item => item.id === snapshot.selectedId);
  if (!Object.prototype.hasOwnProperty.call(snapshot, "selectedSource")) return recording;
  if (!snapshot.selectedSource) return null;
  return snapshot.selectedSource.kind === "video" ? { ...recording, ...snapshot.selectedSource } : snapshot.selectedSource;
};
const sourceKind = (item = source()) => item?.kind || (item ? "video" : "");
const sourceKey = (snapshot = state) => {
  const item = source(snapshot);
  return item ? [sourceKind(item), item.id, item.path || "", item.sha256 || ""].join(":") : "";
};
const video = () => sourceKind() === "video" ? state.videos.find(item => item.id === state.selectedId) || source() : null;
const outputs = (...kinds) => state.artifacts.filter(item => item.exists && (!kinds.length || kinds.includes(item.kind)));
const draftKey = key => active === "settings" ? "settings:" + key : sourceKey() + ":" + active + ":" + key;
const status = (text, error = false) => {
  $("status").textContent = text;
  $("status").dataset.error = String(error);
  if ($("profile-dialog").open) {
    $("profile-message").textContent = text;
    $("profile-message").dataset.error = String(error);
  }
};

function element(tag, className = "", value = "") {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== "") node.textContent = value;
  return node;
}

function button(label, onClick, { primary = false, enabled = true, className = "" } = {}) {
  const node = element("button", "button " + className + (primary ? " primary" : ""), label);
  node.type = "button";
  node.disabled = !enabled;
  node.addEventListener("click", onClick);
  return node;
}

function send(command, payload) {
  if (!bridge) return Promise.reject(new Error("Open this workspace in Yumlog Studio to run local tools."));
  const requestId = String(++request);
  return new Promise(resolve => {
    responses.set(requestId, resolve);
    bridge.postMessage({ command, requestId, ...payload });
  });
}

async function run(command, payload = {}) {
  if (pending) return;
  let loadSaved = false;
  setBusy(true);
  if (command !== "readArtifact") status(busyLabels[command] || "Working…");
  try {
    const reply = await send(command, payload);
    if (reply.cancelled) {
      status("Ready");
      return;
    }
    if (reply.state) {
      if (sourceKey() !== sourceKey(reply.state)) {
        pauseMedia();
        cursors.delete(source()?.id);
        selectedOutput = "";
        selectedPhoto = "";
        clipPreview = "";
        flipped = false;
        if (["select", "selectVideo", "import", "record"].includes(command)) active = "video";
        stageKey = "";
        previews.clear();
        npuRecognition = null;
        bitcubeAsset = null;
        bitcubeRevision++;
        atomicLibrary = null;
        atomicQuery = "";
        atomicModality = "all";
        atomicPage = 0;
        atomicFlips.clear();
        libraryRevision++;
        agentVoiceManifest = null;
        agentVoiceError = "";
        agentVoiceFlips.clear();
        agentVoicePages.clear();
        agentVoiceRevision++;
        voiceSlice = null;
        loadSaved = true;
      }
      state = reply.state;
    }
    if (reply.error) {
      render();
      throw new Error(reply.error);
    }
    if (command === "catalog") capabilities = reply.data || [];
    if (command === "visionStatus" || command === "provisionVision") {
      imageVisionStatus = typeof reply.data === "string" ? JSON.parse(reply.data) : reply.data;
      stageKey = "";
    }
    if (command === "detectLocalTools") {
      localToolDetection = typeof reply.data === "string" ? JSON.parse(reply.data) : reply.data;
    }
    if (command === "npuStatus") npuReadiness = typeof reply.data === "string" ? JSON.parse(reply.data) : reply.data;
    if (command === "npuRecognize") npuRecognition = typeof reply.data === "string" ? JSON.parse(reply.data) : reply.data;
    if (command === "voices") voices = reply.data || [];
    if (command === "agentVoices" || command === "detectAgentVoices") {
      agentVoiceManifest = typeof reply.data === "string" ? JSON.parse(reply.data) : reply.data;
      agentVoiceError = "";
      agentVoiceRevision++;
      if (command === "detectAgentVoices") {
        agentVoiceFlips.clear();
        agentVoicePages.clear();
      }
    }
    if (command === "library") {
      atomicLibrary = typeof reply.data === "string" ? JSON.parse(reply.data) : reply.data;
      libraryRevision++;
    }
    if (command === "bitcube") {
      bitcubeAsset = typeof reply.data === "string" ? JSON.parse(reply.data) : reply.data;
      bitcubeRevision++;
    }
    if (command === "harvestWorkspace") {
      harvestResult = typeof reply.data === "string" ? JSON.parse(reply.data) : reply.data;
    }
    if (command === "selectPhoto") selectedPhoto = payload.photoId;
    if (command === "refreshLibraries") {
      assetPage = 0;
      connectedRevision++;
    }
    if (command === "decimateLibrary") {
      const report = typeof reply.data === "string" ? JSON.parse(reply.data) : reply.data;
      if (report) libraryBatches.set(payload.libraryId, report);
      connectedRevision++;
    }
    if (command === "newProject" || command === "selectProject" || command === "refreshContext") {
      bitcubeAsset = null;
    }
    if (["decimate", "decimateLibrary", "analyzeImage", "importAnalysis", "attachDocument"].includes(command)) {
      atomicLibrary = null;
      bitcubeAsset = null;
      bitcubeRevision++;
      previews.clear();
      atomicPage = 0;
      libraryRevision++;
      loadSaved = true;
      if (outputs("atomicLibrary").length) {
        const libraryReply = await send("library", {});
        if (libraryReply.state) state = libraryReply.state;
        if (libraryReply.error) throw new Error(libraryReply.error);
        atomicLibrary = typeof libraryReply.data === "string" ? JSON.parse(libraryReply.data) : libraryReply.data;
        libraryRevision++;
      }
    }
    if (command === "readArtifact") {
      previews.set(payload.artifactId, reply.data || "");
      stageKey = "";
    }
    if (command === "ocr" && sourceKind() === "image") {
      const text = outputs("imageText", "ocr").find(item => /\.txt$/i.test(item.name));
      if (text) {
        const extracted = await send("readArtifact", { artifactId: text.id });
        if (extracted.state) state = extracted.state;
        if (extracted.error) throw new Error(extracted.error);
        previews.set(text.id, extracted.data || "");
        selectedOutput = text.id;
        stageKey = "";
      }
    }
    if (command === "saveSettings") {
      for (const name of ["outputDirectory", "screenshotDirectory", "ffmpegPath", "whisperPath", "whisperModel", "genAudioPython", "genAudioRoot", "genAudioEngine", "genAudioVoice", "vibeVoiceModel", "imageAnalysisMode", "omniParserEndpoint", "localVisionEndpoint", "visionModel"]) drafts.delete("settings:" + name);
    }
    if (["refreshScreenshots", "chooseScreenshotsDirectory", "setScreenshotDirectory", "saveSettings"].includes(command)) {
      photoPage = 0;
      selectedPhoto = "";
      previewPhoto = "";
      photoSearchResults = null;
      photoSearchQuery = "";
      stageKey = "";
      drafts.delete("settings:screenshotDirectory");
    }
    render();
    const batch = command === "decimateLibrary" && libraryBatches.get(payload.libraryId);
    status(batch ? batchSummary(batch) + (reply.message ? " · " + reply.message : "") : reply.message || "Ready");
    return reply;
  } catch (error) {
    loadSaved = false;
    deferredTabLoad = false;
    status(error.message, true);
    if (command === "setSize") $("card-size").value = state.settings.cardSize;
    if (command === "agentVoices" || command === "detectAgentVoices") {
      agentVoiceError = error.message;
      agentVoiceRevision++;
      renderCard();
    }
  } finally {
    setBusy(false);
    if (loadSaved || deferredTabLoad) {
      deferredTabLoad = false;
      loadTabAssets();
    }
  }
}

function showUpdateNotice(notice) {
  // Non-blocking: only a newer release shows a banner; every other result stays in the log.
  if (!notice || notice.status !== "update-available") return;
  const bar = $("update-notice");
  bar.replaceChildren(
    element("span", "", `Yumlog ${notice.latest} is available (running ${notice.current}).`),
    button("View release", () => send("openRelease", {}).then(reply => reply.error && status(reply.error, true))),
    button("Dismiss", () => { bar.hidden = true; }));
  bar.hidden = false;
}

bridge?.addEventListener("message", event => {
  const reply = event.data;
  if (reply.updateNotice) { showUpdateNotice(reply.updateNotice); return; }
  if (typeof reply.requestId === "string" && reply.requestId.startsWith("startup-")) {
    if (reply.state) { state = reply.state; render(); }
    status(reply.message || "Ready");
    return;
  }
  responses.get(reply.requestId)?.(reply);
  responses.delete(reply.requestId);
});

function setBusy(value) {
  pending = value;
  $("workspace").setAttribute("aria-busy", String(value));
  $("profile-dialog").setAttribute("aria-busy", String(value));
  for (const control of document.querySelectorAll("[data-native-action], #import, #card-size, #output-folder, #profile-wsl-distribution")) {
    control.disabled = value || control.dataset.nativeAction === "unavailable";
  }
}

function act(title, command, payload = {}, options = {}) {
  const available = options.enabled !== false;
  const control = button(title, () => run(command, typeof payload === "function" ? payload() : payload),
    { ...options, enabled: available && !pending });
  control.dataset.nativeAction = available ? "available" : "unavailable";
  control.dataset.command = command;
  return control;
}

function clock(seconds) {
  const whole = Math.max(0, Math.floor(seconds || 0));
  const h = Math.floor(whole / 3600);
  const m = String(Math.floor(whole / 60) % 60).padStart(2, "0");
  const s = String(whole % 60).padStart(2, "0");
  return h ? h + ":" + m + ":" + s : m + ":" + s;
}

function bytes(value) {
  return value < 1048576 ? Math.round(value / 1024) + " KB" : (value / 1048576).toFixed(1) + " MB";
}

function settingsPayload() {
  return Object.fromEntries(settingsDefinitions.flatMap(([, fields]) => fields).map(([key]) => [
    key, drafts.get("settings:" + key) ?? state.settings[key] ?? ""
  ]));
}

function stack(...children) {
  const node = element("div", "stack");
  node.append(...children);
  return node;
}

function field(label, name, fallback = "", { type = "text", min, max, step, options, suggestions = [] } = {}) {
  const wrapper = element("label", "field", label);
  const input = element(options ? "select" : type === "textarea" ? "textarea" : "input");
  if (options) {
    for (const value of options) {
      const option = element("option", "", value);
      option.value = value;
      input.append(option);
    }
  } else if (type === "number") {
    Object.assign(input, { type, min, max, step });
  }
  input.value = drafts.get(draftKey(name)) ?? fallback;
  if (!options && suggestions.length) {
    const listId = "suggestions-" + name;
    let list = $(listId);
    if (!list) {
      list = element("datalist");
      list.id = listId;
      document.body.append(list);
    }
    list.replaceChildren(...suggestions.filter(Boolean).map(value => {
      const option = element("option");
      option.value = value;
      return option;
    }));
    input.setAttribute("list", listId);
  }
  if (options && !options.includes(input.value)) input.value = options[0] || "";
  const key = draftKey(name);
  input.addEventListener("input", () => drafts.set(key, input.value));
  wrapper.append(input);
  return { wrapper, input, value: () => input.value };
}

const numberField = (label, name, fallback, min, max, step = "0.01") => field(label, name, fallback, { type: "number", min, max, step });

function facts(entries) {
  const node = element("dl", "facts");
  for (const [label, value] of entries) {
    const item = element("div");
    item.append(element("dt", "", label), element("dd", "", String(value)));
    node.append(item);
  }
  return node;
}

function empty(title, description, action) {
  const surface = element("div", "stage");
  const content = element("div", "empty-stage");
  const icon = element("span", "play-glyph", active === "video" ? "▷" : "◈");
  icon.setAttribute("aria-hidden", "true");
  content.append(icon, element("h3", "", title), element("p", "", description));
  if (action) content.append(action);
  surface.append(content);
  return surface;
}

function projectVideos() {
  const selected = state.selectedProjectId || "";
  return selected ? (state.videos || []).filter(item => item.projectId === selected) : (state.videos || []);
}

function renderProjects() {
  const projects = state.projects || [];
  const count = $("project-count");
  if (count) count.textContent = String(projects.length);
  const path = $("workspace-copy");
  if (path) {
    path.textContent = state.workspacePath || state.settings?.outputDirectory || "Select output folder";
    path.title = path.textContent;
  }
  const list = $("project-list");
  if (!list) return;
  list.replaceChildren();
  if (!projects.length) {
    list.append(element("p", "library-empty", "New project groups recordings, extracted audio and bitcubes."));
  }
  for (const project of projects) {
    const tile = element("button", "project-item");
    tile.type = "button";
    tile.title = project.path;
    tile.setAttribute("aria-current", String(project.id === (state.selectedProjectId || "")));
    const avatar = element("span", "project-avatar", (project.name || "?")[0]);
    const text = element("span");
    text.append(element("span", "tile-title", project.name),
      element("small", "tile-meta", (project.recordingCount || 0) + " recordings · " + (project.outputCount || 0) + " outputs"));
    tile.append(avatar, text);
    tile.addEventListener("click", async () => {
      if (pending) return;
      await run("selectProject", { projectId: project.id === state.selectedProjectId ? "" : project.id });
    });
    list.append(tile);
  }
}

function renderLibrary() {
  renderProjects();
  const query = $("search").value.trim().toLocaleLowerCase();
  const visible = projectVideos();
  const matches = visible.filter(item => item.name.toLocaleLowerCase().includes(query));
  $("library-count").textContent = visible.length;
  const list = $("recordings");
  list.replaceChildren();
  if (!matches.length) {
    list.append(element("p", "library-empty", visible.length ? "No matching recordings." : (state.selectedProjectId ? "Open a video or record to add it to this project." : "Open a video or record your desktop to start.")));
  }
  for (const item of matches) {
    const tile = element("button", "recording-tile");
    tile.type = "button";
    tile.title = item.name;
    tile.setAttribute("aria-current", String(sourceKind() === "video" && item.id === source()?.id));
    const thumbnail = element("span", "tile-preview");
    if (item.hasPoster) {
      const img = element("img");
      Object.assign(img, { src: media(item.id + "-poster"), alt: "", loading: "lazy" });
      thumbnail.append(img);
    } else {
      thumbnail.textContent = "▷";
      thumbnail.setAttribute("aria-hidden", "true");
    }
    const text = element("span");
    text.append(element("span", "tile-title", item.title),
      element("small", "tile-meta", !item.exists ? "Source unavailable" : item.media?.duration ? clock(item.media.duration) : item.name.split(".").pop().toUpperCase()));
    tile.append(thumbnail, text);
    tile.addEventListener("click", async () => {
      if (pending) return;
      await run("select", { videoId: item.id });
      if (document.body.dataset.libraryOpen === "true") setLibrary(false);
      else list.querySelector('[aria-current="true"]')?.focus();
    });
    list.append(tile);
  }
}

function setLibrary(open) {
  document.body.dataset.libraryOpen = String(open);
  $("library-toggle").setAttribute("aria-expanded", String(open));
  if (open) $("search").focus();
}

function setWorkspaceLayer(layer) {
  if (!["studio", "paperboy", "npu"].includes(layer)) return;
  if (workspaceLayer !== layer) pauseMedia();
  workspaceLayer = layer;
  $("workspace").dataset.activeLayer = layer;
  document.querySelectorAll("#layer-switcher [data-layer]").forEach(control =>
    control.setAttribute("aria-pressed", String(control.dataset.layer === layer)));
  renderWorkspaceLayers();
  if (layer === "npu" && !npuReadiness && !pending) void run("npuStatus");
}

function layerHeader(eyebrow, title, description) {
  const header = element("header", "layer-hero");
  const copy = element("div");
  copy.append(element("span", "layer-eyebrow", eyebrow), element("h2", "", title), element("p", "hint", description));
  header.append(copy);
  return header;
}

function renderPaperboyLayer() {
  const root = $("paperboy-layer");
  const card = state.paperboy;
  if (!card) {
    const shell = element("div", "layer-shell");
    shell.append(layerHeader("Paperboy delivery", "Agent card layer",
      "Select a screenshot, recording or connected source to populate the full Paperboy delivery layout."));
    const blank = element("div", "layer-empty");
    blank.append(element("span", "layer-glyph", "P"), element("h3", "", "No Paperboy card selected"),
      element("p", "hint", "The foreground Studio card remains available while this delivery surface waits for a source."));
    shell.append(blank);
    root.replaceChildren(shell);
    return;
  }

  const shell = element("div", "layer-shell");
  const hero = layerHeader("Paperboy delivery · AgentCard 3.1", card.title, "Full manifest, delivery role and source-linked artifacts behind Yumlog Studio.");
  const badge = element("span", "layer-state", card.liveTileState || "unknown");
  badge.dataset.state = card.liveTileState || "unknown";
  hero.append(badge);

  const toolbar = element("div", "layer-toolbar");
  toolbar.append(
    act("Save card JSON", "exportCard", {}, { primary: true }),
    act("Copy card JSON", "copyCard"),
    act("Copy schema", "copySchema"),
    act("Build Paperboy bundle", "bundle", {}, { enabled: !!source()?.exists }));

  const summary = element("section", "layer-panel layer-summary");
  summary.append(element("h3", "", "Delivery manifest"),
    facts([
      ["State", ({ ready: "Ready", completed: "Analysis saved", partial: "Partial analysis",
        "not-analyzed": "Not analyzed", "not-supported": "Unsupported source", failed: "Analysis failed" })[card.liveTileState] || "Source unavailable"],
      ["Artifacts", card.artifacts.filter(item => item.exists).length],
      ["Card size", card.flipcard.size],
      ["Source", source()?.name || "Selected source"]
    ]));

  const flow = element("section", "layer-panel");
  flow.append(element("h3", "", "Paperboy role map"));
  const tabs = element("div", "paperboy-role-grid");
  for (const tab of card.flipcard.tabs || []) {
    const item = button("", () => {
      setWorkspaceLayer("studio");
      switchTab(tab.key);
    });
    item.className = "paperboy-role" + (tab.key === active ? " active" : "");
    item.append(element("span", "paperboy-role-name", tab.label), element("strong", "", tab.role), element("span", "hint", [
      tab.inputs?.length ? "In: " + tab.inputs.join(", ") : "No declared inputs",
      tab.outputs?.length ? "Out: " + tab.outputs.join(", ") : "No declared outputs"
    ].join(" · ")));
    tabs.append(item);
  }
  flow.append(tabs);

  const artifacts = element("section", "layer-panel");
  artifacts.append(element("h3", "", "Package inputs"));
  const grid = element("div", "paperboy-artifact-grid");
  const available = (card.artifacts || []).filter(item => item.exists);
  for (const item of available.slice(0, 12)) {
    const tile = element("article", "paperboy-artifact");
    tile.append(element("strong", "", item.kind || "artifact"),
      element("span", "", item.name || item.path || "Unnamed artifact"),
      element("small", "", bytes(Number(item.bytes) || 0)));
    grid.append(tile);
  }
  if (!available.length) grid.append(element("p", "hint", "No generated artifacts yet. The original source remains available to the bundle action."));
  artifacts.append(grid);

  const contract = element("details", "layer-panel layer-contract");
  contract.append(element("summary", "", "Full Paperboy card JSON"), element("pre", "code", JSON.stringify(card, null, 2)));
  shell.append(hero, toolbar, summary, flow, artifacts, contract);
  root.replaceChildren(shell);
}

function renderNpuLayer() {
  const root = $("npu-layer");
  const item = source();
  const isImage = item?.exists && sourceKind(item) === "image";
  const readiness = npuReadiness || {};
  const ready = readiness.ready ?? readiness.Ready;
  const recognition = npuRecognition || {};
  const shell = element("div", "layer-shell");
  const hero = layerHeader("NPU card · emulated CPU target", "Local visual runtime",
    "Windows.Media.Ocr executes locally on the CPU as an NPU-emulation target. No physical NPU is selected, and no model provisioning or remote request is required.");
  const stateBadge = element("span", "layer-state", ready == null ? "Not checked" : ready ? "Ready" : "Unavailable");
  stateBadge.dataset.state = ready == null ? "unknown" : ready ? "ready" : "blocked";
  hero.append(stateBadge);

  const toolbar = element("div", "layer-toolbar");
  toolbar.append(
    act("Refresh runtime", "npuStatus"),
    act("Recognize selected image", "npuRecognize", {}, { primary: true, enabled: isImage && ready !== false }));

  const grid = element("div", "npu-card-grid");
  const runtime = element("section", "layer-panel npu-runtime-card");
  runtime.append(element("h3", "", "Runtime card"),
    facts([
      ["Provider", recognition.provider || recognition.Provider || "npu-emulated-cpu"],
      ["Readiness", readiness.code || readiness.Code || "not-checked"],
      ["OCR lines", (recognition.lines || recognition.Lines || []).length || 0],
      ["Execution", "Local · CPU emulation (no NPU)"]
    ]),
    element("p", "hint", readiness.message || readiness.Message || "Probe the runtime to verify an installed OCR language."));

  const input = element("section", "layer-panel npu-input-card");
  input.append(element("h3", "", "Selected input"));
  if (isImage) {
    const image = element("img", "npu-source-preview");
    Object.assign(image, { src: media(item.id), alt: item.name, loading: "lazy" });
    input.append(image, facts([["Source", item.name], ["Size", bytes(item.bytes || 0)],
      ["Dimensions", item.width && item.height ? `${item.width} × ${item.height}` : "Not measured"]]));
  } else {
    input.append(element("div", "npu-no-source"),
      element("p", "hint", "Select an image from Screenshots or Connected libraries in the foreground Studio card, then return to this layer."));
  }

  const output = element("section", "layer-panel npu-output-card");
  output.append(element("h3", "", "Recognized text"));
  if (recognition.text || recognition.Text) {
    output.append(element("pre", "npu-recognition", recognition.text || recognition.Text));
    if ((recognition.lines || recognition.Lines || []).length) {
      output.append(element("p", "hint", recognition.message || recognition.Message || "OCR completed."));
    }
  } else if (recognition.message || recognition.Message) {
    output.append(element("p", "hint", recognition.message || recognition.Message));
  } else {
    output.append(element("p", "hint", "Run recognition on a selected image to populate this NPU card."));
  }

  grid.append(runtime, input, output);
  shell.append(hero, toolbar, grid);
  root.replaceChildren(shell);
}

function renderWorkspaceLayers() {
  $("paperboy-layer").hidden = workspaceLayer !== "paperboy";
  $("npu-layer").hidden = workspaceLayer !== "npu";
  $("studio-foreground").inert = false;
  if (workspaceLayer === "paperboy") renderPaperboyLayer();
  if (workspaceLayer === "npu") renderNpuLayer();
}

function pauseMedia() {
  $("tool-face").querySelectorAll("video, audio").forEach(item => item.pause());
}

function setFlip(value) {
  flipped = value && !!state.paperboy;
  if (flipped) pauseMedia();
  $("card").dataset.flipped = String(flipped);
  $("tool-face").inert = flipped;
  $("paperboy-face").inert = !flipped;
  $("flip").setAttribute("aria-expanded", String(flipped));
  $("flip").textContent = flipped ? "⇄  Tool view" : "⇄  Paperboy";
  renderPane();
}

function switchTab(key) {
  if (key !== active) pauseMedia();
  const changed = active !== key;
  if (changed) {
    selectedOutput = "";
    if (key !== "video") voiceSlice = null;
  }
  active = key;
  renderCard();
  if (changed) loadTabAssets();
  if (changed && !flipped && matchMedia("(max-width: 820px)").matches) {
    $("card-title").scrollIntoView({ block: "nearest" });
  }
}

function loadTabAssets() {
  if (pending) { deferredTabLoad = true; return; }
  if (active === "settings" && !localToolDetection) void run("detectLocalTools");
  if (!source()) return;
  if (active === "library" && !atomicLibrary && outputs("atomicLibrary").length) void run("library");
  if (active === "bitcube" && !currentBitcube() && outputs("bitcube").length) {
    // The text preview is bounded; load the typed cube so large point arrays remain intact.
    void run("bitcube");
  }
  if (["agents", "voices"].includes(active) && video() && !agentVoiceManifest && outputs("agentVoices").length) {
    void run("agentVoices");
  }
}

function renderTabs() {
  const bar = $("tabs");
  if (bar.children.length !== state.tabs.length) {
    const controls = state.tabs.map((tab, index) => {
      const node = element("button", "tab");
      node.type = "button";
      node.id = "tab-" + tab.key;
      node.setAttribute("role", "tab");
      node.setAttribute("aria-controls", "card-panel");
      const icon = element("i", "tab-icon", tabIcons[tab.key] || "");
      icon.setAttribute("aria-hidden", "true");
      node.append(icon, element("span", "", tab.label));
      node.addEventListener("click", () => switchTab(tab.key));
      node.addEventListener("keydown", event => {
        let next;
        switch (event.key) {
          case "ArrowRight": next = (index + 1) % state.tabs.length; break;
          case "ArrowLeft": next = (index + state.tabs.length - 1) % state.tabs.length; break;
          case "Home": next = 0; break;
          case "End": next = state.tabs.length - 1; break;
          default: return;
        }
        event.preventDefault();
        switchTab(state.tabs[next].key);
        bar.children[next].focus();
        bar.children[next].scrollIntoView({ block: "nearest", inline: "nearest" });
      });
      return node;
    });
    bar.replaceChildren(...controls);
  }
  Array.from(bar.children).forEach((node, index) => {
    const isActive = state.tabs[index].key === active;
    node.tabIndex = isActive ? 0 : -1;
    node.setAttribute("aria-selected", String(isActive));
  });
  if (bar.children.length) $("card-panel").setAttribute("aria-labelledby", "tab-" + active);
}

function seek(seconds, slice = null) {
  if (!Number.isFinite(seconds) || !video()?.exists) return;
  cursors.set(state.selectedId, seconds);
  voiceSlice = slice;
  clipPreview = "";
  setFlip(false);
  switchTab("video");
  const player = $("player");
  if (!slice && player?.readyState > 0) player.currentTime = Math.min(seconds, player.duration || seconds);
}

function videoSurface(item) {
  if (!item) return empty("Choose a source", "Select a screenshot or connected library asset, open a video, or record the desktop.", act("Open video", "import", {}, { primary: true }));
  if (!item.exists) return empty("Source file unavailable", "Open the file from its new location to add it to the library.", act("Open video", "import"));
  if (sourceKind(item) !== "video") {
    const wrap = element("section", "selected-source");
    wrap.append(element("h3", "", sourceKind(item) === "image" ? "Selected image" : "Selected document"),
      element("p", "hint", item.name));
    if (sourceKind(item) === "image") wrap.append(sourceImage(item));
    wrap.append(button("Open Insights", () => switchTab("insights")));
    return wrap;
  }
  const selected = outputs("clip").find(clip => clip.id === clipPreview);
  const wrap = element("div", "stage");
  const player = element("video");
  Object.assign(player, { id: "player", controls: true, preload: "metadata", src: media(selected?.id || item.id) });
  player.setAttribute("aria-label", selected ? "Clip preview" : "Recording preview");
  if (item.hasPoster && !selected) player.poster = media(item.id + "-poster");
  if (!selected && voiceSlice) configureVoiceSlice(player, voiceSlice.turn);
  if (!selected && !voiceSlice) {
    player.addEventListener("loadedmetadata", () => {
      const saved = cursors.get(item.id) || 0;
      if (saved && Number.isFinite(player.duration)) player.currentTime = Math.min(saved, player.duration);
    });
  }
  if (!selected) player.addEventListener("timeupdate", () => cursors.set(item.id, player.currentTime));
  player.addEventListener("error", () => {
    if (player.isConnected) wrap.replaceChildren(empty("Preview unavailable",
      "Open the source in your default player, or export a compatible MP4 clip.",
      selected ? act("Open clip", "openArtifact", { artifactId: selected.id }) : act("Open source", "openSource")).firstChild);
  });
  wrap.append(player);
  return wrap;
}

function imagePreview(src, alt, unavailable = "Image preview unavailable. The source remains selected for local analysis.", overlaySrc = "", vision = null) {
  const wrap = element("section", "image-preview");
  wrap.setAttribute("aria-label", "Image preview: " + alt);
  const controls = element("div", "image-zoom-controls");
  controls.setAttribute("role", "group");
  controls.setAttribute("aria-label", "Image zoom controls");
  const viewport = element("div", "image-viewport");
  viewport.tabIndex = 0;
  viewport.setAttribute("role", "region");
  viewport.setAttribute("aria-label", "Scrollable image: " + alt);
  const surface = element("div", "image-surface");
  const image = element("img", "image-zoom-image");
  Object.assign(image, { alt, decoding: "async", draggable: false });
  const overlay = overlaySrc ? element("img", "image-layer-overlay") : null;
  if (overlay) Object.assign(overlay, { src: overlaySrc, alt: "", draggable: false, hidden: true });
  const annotationLayer = tag => {
    if (tag.evidenceLayer) return tag.evidenceLayer;
    if (String(tag.confidence?.source || "").toLowerCase().includes("review")) return "review";
    const sources = (tag.observations || []).map(observation => String(observation.source || "").toLowerCase());
    if (sources.some(source => source.includes("omniparser"))) return "region";
    if (sources.some(source => source.includes("review"))) return "review";
    return "ocr";
  };
  const rawTags = Array.isArray(vision?.tags) ? vision.tags.filter(tag =>
    tag?.bounds && [tag.bounds.x, tag.bounds.y, tag.bounds.width, tag.bounds.height].every(Number.isFinite) &&
    tag.bounds.width > 0 && tag.bounds.height > 0) : [];
  const dedupedTags = [];
  for (const tag of rawTags) {
    if (!dedupedTags.some(item => item.id === tag.id)) dedupedTags.push({ id: tag.id, tag });
  }
  const providerViews = [];
  const ocrWords = [];
  for (const { tag } of dedupedTags) {
    const observations = tag.observations || [];
    const omni = observations.find(observation => observation.source === "omniparser");
    const ocr = observations.find(observation => observation.source === "windows-ai-ocr" || observation.source === "windows-media-ocr");
    const review = observations.find(observation => observation.source === "local-model-review");
    if (omni) {
      providerViews.push({
        ...tag, id: tag.id + ":omni-view", label: omni.label || tag.label, role: omni.role || tag.role,
        evidenceLayer: "region",
        confidence: {
          score: omni.score ?? null, source: "omniparser", model: omni.model ?? null,
          evidenceIds: [omni.id], calibrated: false
        }
      });
    }
    if (review) {
      providerViews.push({
        ...tag, id: tag.id + ":review-view", label: review.label || tag.label, role: review.role || tag.role,
        evidenceLayer: "review",
        confidence: {
          score: review.score ?? tag.confidence?.score ?? null,
          source: "local-model-review", model: review.model ?? tag.confidence?.model ?? null,
          evidenceIds: review.evidenceIds || tag.confidence?.evidenceIds || [], calibrated: false
        }
      });
    }
    if (ocr) {
      ocrWords.push({
        ...tag, id: tag.id + ":ocr-view", label: ocr.label || tag.label, role: ocr.role || tag.role,
        evidenceLayer: "ocr",
        confidence: {
          score: ocr.score ?? null, source: ocr.source, model: ocr.model ?? null,
          evidenceIds: [ocr.id], calibrated: false
        }
      });
    }
    if (!omni && !review && !ocr) providerViews.push(tag);
  }
  const lines = [];
  for (const word of ocrWords.sort((left, right) =>
    (left.bounds.y - right.bounds.y) || (left.bounds.x - right.bounds.x))) {
    const center = word.bounds.y + word.bounds.height / 2;
    let line = lines.find(candidate =>
      Math.abs(center - candidate.center) <= Math.max(4, Math.min(word.bounds.height, candidate.height) * .65));
    if (!line) {
      line = { center, height: word.bounds.height, members: [] };
      lines.push(line);
    }
    line.members.push(word);
    line.center = line.members.reduce((sum, member) => sum + member.bounds.y + member.bounds.height / 2, 0) / line.members.length;
    line.height = line.members.reduce((sum, member) => sum + member.bounds.height, 0) / line.members.length;
  }
  const groupedOcr = [];
  for (const line of lines) {
    line.members.sort((left, right) => left.bounds.x - right.bounds.x);
    const chunks = [];
    for (const word of line.members) {
      const current = chunks[chunks.length - 1];
      const previous = current?.[current.length - 1];
      const gap = previous ? word.bounds.x - (previous.bounds.x + previous.bounds.width) : 0;
      if (!current || gap > Math.max(48, Math.max(previous.bounds.height, word.bounds.height) * 5)) chunks.push([word]);
      else current.push(word);
    }
    for (const members of chunks) {
      const x = Math.min(...members.map(tag => tag.bounds.x));
      const y = Math.min(...members.map(tag => tag.bounds.y));
      const right = Math.max(...members.map(tag => tag.bounds.x + tag.bounds.width));
      const bottom = Math.max(...members.map(tag => tag.bounds.y + tag.bounds.height));
      groupedOcr.push({
        id: `ocr-line-${Math.round(x)}-${Math.round(y)}-${Math.round(right - x)}`,
        label: members.map(tag => tag.label || "").filter(Boolean).join(" "),
        role: "text-line",
        bounds: { x, y, width: right - x, height: bottom - y },
        confidence: {
          score: null, source: "grouped-ocr-no-confidence", model: null, calibrated: false,
          evidenceIds: [...new Set(members.flatMap(tag => tag.confidence?.evidenceIds || []))]
        },
        observations: members.flatMap(tag => tag.observations || []),
        groupedMemberCount: members.length
      });
    }
  }
  const tags = [
    ...providerViews,
    ...groupedOcr
  ];
  const annotations = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  annotations.classList.add("image-annotation-layer");
  annotations.setAttribute("role", "group");
  annotations.setAttribute("aria-label", "Interactive semantic and OCR annotations");
  annotations.toggleAttribute("hidden", tags.length === 0);
  const popup = element("section", "image-tag-popup");
  popup.hidden = true;
  popup.setAttribute("aria-live", "polite");
  popup.setAttribute("aria-label", "Selected image tag");
  let selectedTag = -1;
  const availableLayers = new Set(tags.map(annotationLayer));
  const enabledLayers = new Set([availableLayers.has("region") ? "region" : availableLayers.has("review") ? "review" : "ocr"]);
  const help = element("p", "hint image-zoom-help",
    "Scroll or drag the image to pan; touch to scroll. Ctrl + wheel to zoom. Focus the image: +/− zoom, 0 fit, 1 actual size, arrows pan. " +
    "100% = one image pixel per CSS pixel; Windows display scaling may differ.");
  help.id = "image-zoom-help-" + (++imagePreviewSequence);
  viewport.setAttribute("aria-describedby", help.id);
  viewport.setAttribute("aria-keyshortcuts", "0 1 ArrowLeft ArrowRight ArrowUp ArrowDown Home End");
  const level = element("output", "image-zoom-level", "Loading image…");
  level.setAttribute("role", "status");
  level.setAttribute("aria-live", "polite");
  level.setAttribute("aria-atomic", "true");
  let scale = 1, minimum = .1, fitted = true, loaded = false, drag = null;
  const maximum = 8;
  const update = () => {
    wrap.dataset.zoom = String(scale);
    wrap.dataset.fit = String(fitted);
    level.textContent = `${Number((scale * 100).toPrecision(3))}%${fitted ? " · Fit" : ""} · ${image.naturalWidth} × ${image.naturalHeight} px`;
    zoomOut.disabled = !loaded || scale <= minimum;
    zoomIn.disabled = !loaded || scale >= maximum;
    fit.disabled = actual.disabled = !loaded;
    fit.setAttribute("aria-pressed", String(fitted));
    actual.setAttribute("aria-pressed", String(!fitted && scale === 1));
    viewport.dataset.pannable = String(viewport.scrollWidth > viewport.clientWidth || viewport.scrollHeight > viewport.clientHeight);
  };
  const sizeImage = () => {
    // Explicit layout pixels, not a transform: the browser's real scroll range follows the image.
    image.style.width = image.naturalWidth * scale + "px";
    image.style.height = image.naturalHeight * scale + "px";
    if (overlay) { overlay.style.width = image.style.width; overlay.style.height = image.style.height; }
    annotations.style.width = image.style.width;
    annotations.style.height = image.style.height;
    annotations.querySelectorAll(".image-annotation-box").forEach(box => box.style.strokeWidth = `${2 / scale}px`);
    annotations.querySelectorAll(".image-annotation-label").forEach(label => label.style.fontSize = `${11 / scale}px`);
  };
  const fitImage = () => {
    if (!loaded || !viewport.clientWidth || !viewport.clientHeight) return;
    fitted = true;
    // Remove the previous zoom's horizontal scrollbar before measuring the fit area.
    image.style.width = image.style.height = "0px";
    if (overlay) overlay.style.width = overlay.style.height = "0px";
    scale = Math.min(1, viewport.clientWidth / image.naturalWidth, viewport.clientHeight / image.naturalHeight);
    minimum = Math.min(.1, scale);
    sizeImage();
    viewport.scrollLeft = viewport.scrollTop = 0;
    update();
  };
  const zoomTo = (value, point, fromStart = false) => {
    if (!loaded || !viewport.clientWidth || !viewport.clientHeight) return;
    const bounds = viewport.getBoundingClientRect();
    const x = point?.x ?? bounds.left + viewport.clientLeft + viewport.clientWidth / 2;
    const y = point?.y ?? bounds.top + viewport.clientTop + viewport.clientHeight / 2;
    const before = image.getBoundingClientRect();
    const imageX = Math.max(0, Math.min(image.naturalWidth, (x - before.left) / scale));
    const imageY = Math.max(0, Math.min(image.naturalHeight, (y - before.top) / scale));
    scale = Math.max(minimum, Math.min(maximum, value));
    fitted = false;
    sizeImage();
    const after = image.getBoundingClientRect();
    viewport.scrollLeft = fromStart ? 0 : viewport.scrollLeft + after.left + imageX * scale - x;
    viewport.scrollTop = fromStart ? 0 : viewport.scrollTop + after.top + imageY * scale - y;
    update();
  };
  const zoomOut = button("−", () => zoomTo(scale / 1.25), { enabled: false });
  zoomOut.setAttribute("aria-label", "Zoom out");
  const zoomIn = button("+", () => zoomTo(scale * 1.25), { enabled: false });
  zoomIn.setAttribute("aria-label", "Zoom in");
  const fit = button("Fit", fitImage, { enabled: false });
  fit.setAttribute("aria-label", "Fit image");
  const actual = button("100%", () => zoomTo(1, null, true), { enabled: false });
  actual.setAttribute("aria-label", "100% — natural image pixels");
  actual.title = "One image pixel per CSS pixel, starting at the top. Windows display scaling may differ.";
  controls.append(zoomOut, zoomIn, fit, actual, level);
  if (overlay) {
    const toggle = button("Bitdot overlay", () => {
      overlay.hidden = !overlay.hidden;
      toggle.setAttribute("aria-pressed", String(!overlay.hidden));
    }, { enabled: false });
    toggle.setAttribute("aria-pressed", "false");
    const validate = () => {
      if (!loaded || !overlay.complete || !overlay.naturalWidth) return;
      toggle.disabled = overlay.naturalWidth !== image.naturalWidth || overlay.naturalHeight !== image.naturalHeight;
      if (toggle.disabled) help.textContent += " Overlay dimensions do not match this source.";
      sizeImage();
    };
    image.addEventListener("load", () => queueMicrotask(validate));
    overlay.addEventListener("load", validate);
    overlay.addEventListener("error", () => { toggle.disabled = true; help.textContent += " The atlas overlay is unavailable."; });
    controls.append(toggle);
  }
  if (tags.length) {
    const layerBox = element("div", "image-layer-controls");
    layerBox.setAttribute("role", "group");
    layerBox.setAttribute("aria-label", "Visible annotation layers");
    const layerDefinitions = [
      ["ocr", "OCR evidence"],
      ["region", "OmniParser regions"],
      ["review", "Local VLM review"]
    ];
    for (const [layer, label] of layerDefinitions) {
      const control = button(label, () => {
        if (enabledLayers.has(layer)) enabledLayers.delete(layer); else enabledLayers.add(layer);
        renderAnnotations();
      });
      control.dataset.layer = layer;
      control.setAttribute("aria-pressed", String(enabledLayers.has(layer)));
      control.disabled = !availableLayers.has(layer);
      layerBox.append(control);
    }
    const tagsToggle = button("Tags + boxes", () => {
      annotations.toggleAttribute("hidden");
      tagsToggle.setAttribute("aria-pressed", String(!annotations.hasAttribute("hidden")));
      if (annotations.hasAttribute("hidden")) closeTag();
    });
    tagsToggle.setAttribute("aria-pressed", "true");
    layerBox.append(tagsToggle);
    controls.append(layerBox);
  }
  surface.append(image);
  if (overlay) surface.append(overlay);
  if (tags.length) surface.append(annotations);
  viewport.append(surface);
  wrap.append(controls, viewport, popup, help);
  const resize = new ResizeObserver(() => {
    if (!wrap.isConnected) { resize.disconnect(); return; }
    if (!loaded) return;
    if (fitted) fitImage(); else update();
  });
  resize.observe(viewport);
  image.addEventListener("load", () => {
    loaded = image.naturalWidth > 0 && image.naturalHeight > 0;
    annotations.setAttribute("viewBox", `0 0 ${image.naturalWidth} ${image.naturalHeight}`);
    renderAnnotations();
    fitImage();
  });
  image.addEventListener("error", () => {
    loaded = false;
    resize.disconnect();
    for (const control of [zoomOut, zoomIn, fit, actual]) control.disabled = true;
    level.textContent = "Image unavailable";
    viewport.replaceChildren(element("p", "hint image-preview-error", unavailable));
  });
  viewport.addEventListener("wheel", event => {
    if (!(event.ctrlKey || event.metaKey) || !loaded) return;
    event.preventDefault();
    const delta = event.deltaY * (event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? viewport.clientHeight : 1);
    zoomTo(scale * Math.exp(-Math.max(-240, Math.min(240, delta)) * .002), { x: event.clientX, y: event.clientY });
  }, { passive: false });
  viewport.addEventListener("keydown", event => {
    if (event.target !== viewport || event.ctrlKey || event.metaKey || event.altKey || !loaded) return;
    if (event.key === "+" || event.key === "=") zoomTo(scale * 1.25);
    else if (event.key === "-") zoomTo(scale / 1.25);
    else if (event.key === "0") fitImage();
    else if (event.key === "1") zoomTo(1, null, true);
    else if (event.key === "ArrowLeft") viewport.scrollLeft -= 40;
    else if (event.key === "ArrowRight") viewport.scrollLeft += 40;
    else if (event.key === "ArrowUp") viewport.scrollTop -= 40;
    else if (event.key === "ArrowDown") viewport.scrollTop += 40;
    else if (event.key === "Home") viewport.scrollLeft = viewport.scrollTop = 0;
    else if (event.key === "End") viewport.scrollTop = viewport.scrollHeight;
    else return;
    event.preventDefault();
    event.stopPropagation();
  });
  image.addEventListener("pointerdown", event => {
    // Leave touch scrolling native and capture only image drags, never text or toolbar controls.
    if (event.pointerType === "touch" || event.button !== 0 || !event.isPrimary ||
      event.ctrlKey || event.metaKey || event.altKey || viewport.dataset.pannable !== "true") return;
    event.preventDefault();
    viewport.focus({ preventScroll: true });
    drag = { id: event.pointerId, x: event.clientX, y: event.clientY, left: viewport.scrollLeft, top: viewport.scrollTop };
    image.setPointerCapture(event.pointerId);
    viewport.dataset.dragging = "true";
  });
  image.addEventListener("pointermove", event => {
    if (drag?.id !== event.pointerId) return;
    viewport.scrollLeft = drag.left - (event.clientX - drag.x);
    viewport.scrollTop = drag.top - (event.clientY - drag.y);
  });
  const stopDrag = event => {
    if (drag?.id !== event.pointerId) return;
    drag = null;
    viewport.dataset.dragging = "false";
    if (image.hasPointerCapture(event.pointerId)) image.releasePointerCapture(event.pointerId);
  };
  for (const type of ["pointerup", "pointercancel", "lostpointercapture"]) image.addEventListener(type, stopDrag);
  const closeTag = () => {
    selectedTag = -1;
    popup.hidden = true;
    annotations.querySelectorAll(".image-annotation-region").forEach(region =>
      region.setAttribute("aria-pressed", "false"));
  };
  const tagLayer = annotationLayer;
  const visibleTags = () => tags.map((tag, index) => ({ tag, index }))
    .filter(({ tag }) => enabledLayers.has(tagLayer(tag)));
  const confidenceText = confidence => {
    if (confidence?.score == null || !Number.isFinite(confidence.score)) return "Not exposed";
    return `${Math.round(confidence.score * 100)}% · ${confidence.source || "unknown source"} · uncalibrated`;
  };
  const renderPopup = index => {
    const tag = tags[index];
    if (!tag) { closeTag(); return; }
    selectedTag = index;
    popup.hidden = false;
    popup.replaceChildren();
    const head = element("div", "image-tag-popup-head");
    const position = tags.findIndex(item => item === tag) + 1;
    head.append(element("strong", "", tag.label || "Unlabeled region"),
      element("small", "", `${position} / ${tags.length}`));
    const close = button("Close", closeTag);
    close.setAttribute("aria-label", "Close tag details");
    head.append(close);
    const nav = element("div", "image-tag-popup-nav");
    const visible = visibleTags();
    const step = direction => {
      if (!visible.length) return;
      const current = visible.findIndex(entry => entry.index === selectedTag);
      const next = (current + direction + visible.length) % visible.length;
      renderPopup(visible[next].index);
    };
    nav.append(button("Previous tag", () => step(-1), { enabled: visible.length > 1 }),
      button("Next tag", () => step(1), { enabled: visible.length > 1 }));
    const evidence = element("div", "image-tag-evidence");
    for (const observation of tag.observations || []) {
      const row = element("article", "image-tag-observation");
      row.append(element("strong", "", observation.label || observation.role || "Observation"),
        element("small", "", [
          observation.source,
          observation.role,
          observation.score == null ? "score not exposed" : `${Math.round(observation.score * 100)}%`
        ].filter(Boolean).join(" · ")),
        observation.id ? element("code", "image-tag-evidence-id", observation.id) : "");
      evidence.append(row);
    }
    const bounds = tag.bounds;
    popup.append(head,
      facts([["Role", tag.role || "Unknown"], ["Layer", tagLayer(tag)], ["Confidence", confidenceText(tag.confidence)],
        ["Bounds", `${Math.round(bounds.x)}, ${Math.round(bounds.y)} · ${Math.round(bounds.width)} × ${Math.round(bounds.height)}`]]),
      element("p", "hint",
        `${(tag.confidence?.evidenceIds || []).length} evidence references · ${Math.max(0, (tag.observations || []).length)} observations. ` +
        `${tag.groupedMemberCount ? `${tag.groupedMemberCount} OCR words are grouped into this line. ` : ""}` +
        "Scores are retained provider values or uncalibrated reviews, not semantic ground truth."),
      evidence, nav);
    annotations.querySelectorAll(".image-annotation-region").forEach(region =>
      region.setAttribute("aria-pressed", String(Number(region.dataset.index) === index)));
    requestAnimationFrame(() => popup.scrollIntoView({ block: "center", inline: "nearest" }));
  };
  function renderAnnotations() {
    annotations.replaceChildren();
    if (!loaded) {
      if (!annotations.hasAttribute("hidden")) controls.querySelectorAll("[data-layer]").forEach(control =>
        control.setAttribute("aria-pressed", String(enabledLayers.has(control.dataset.layer))));
      return;
    }
    for (const { tag, index } of visibleTags()) {
      const bounds = tag.bounds;
      const group = document.createElementNS("http://www.w3.org/2000/svg", "g");
      group.classList.add("image-annotation-region");
      group.dataset.index = String(index);
      group.dataset.layer = tagLayer(tag);
      group.tabIndex = 0;
      group.setAttribute("role", "button");
      group.setAttribute("aria-label", `${tag.label || "Unlabeled region"}, ${tag.role || "unknown role"}, ${confidenceText(tag.confidence)}`);
      group.setAttribute("aria-pressed", String(index === selectedTag));
      const box = document.createElementNS("http://www.w3.org/2000/svg", "rect");
      box.classList.add("image-annotation-box");
      box.setAttribute("x", Math.max(0, bounds.x));
      box.setAttribute("y", Math.max(0, bounds.y));
      box.setAttribute("width", Math.max(1, bounds.width));
      box.setAttribute("height", Math.max(1, bounds.height));
      const label = document.createElementNS("http://www.w3.org/2000/svg", "text");
      label.classList.add("image-annotation-label");
      label.setAttribute("x", Math.max(0, bounds.x) + 4 / scale);
      label.setAttribute("y", Math.max(12 / scale, bounds.y - 4 / scale));
      label.textContent = tag.label || tag.role || "region";
      group.append(box, label);
      const select = event => {
        event.preventDefault();
        event.stopPropagation();
        renderPopup(index);
      };
      group.addEventListener("click", select);
      group.addEventListener("keydown", event => {
        if (event.key === "Enter" || event.key === " ") select(event);
      });
      annotations.append(group);
    }
    controls.querySelectorAll("[data-layer]").forEach(control =>
      control.setAttribute("aria-pressed", String(enabledLayers.has(control.dataset.layer))));
    sizeImage();
  }
  image.src = src;
  return wrap;
}

function sourceImage(item) {
  const overlay = outputs("atlasOverlay")[0];
  return imagePreview(media(item.id), item.name, undefined, overlay ? media(overlay.id) : "", item.vision);
}

function outputList(items, { frames = false } = {}) {
  const list = element("div", frames ? "frame-grid" : "item-list");
  for (const item of items) {
    const control = element("button", frames ? "frame-tile" : "output-row");
    control.type = "button";
    control.title = item.name;
    control.dataset.output = item.id;
    control.setAttribute("aria-pressed", String(item.id === selectedOutput));
    const details = item.start == null ? item.name : clock(item.start) + " · " + item.name;
    if (frames) {
      const image = element("img");
      Object.assign(image, { src: media(item.id), alt: "", loading: "lazy" });
      control.append(image, element("span", "", details));
    } else {
      control.append(element("span", "", details), element("small", "", outputLabels[item.kind] || item.kind));
    }
    control.addEventListener("click", () => {
      selectedOutput = item.id;
      list.querySelectorAll("button").forEach(row => row.setAttribute("aria-pressed", String(row === control)));
      if (["transcript", "insights", "voices"].includes(active)) {
        renderFront(source());
        Array.from($("tool-face").querySelectorAll("[data-output]")).find(row => row.dataset.output === item.id)?.focus();
      }
      renderPane();
    });
    list.append(control);
  }
  return list;
}

function photoGallery() {
  const gallery = state.screenshotGallery;
  const wrap = element("section", "photo-gallery");
  wrap.setAttribute("aria-label", "Screenshot photo gallery");
  const header = element("div", "photo-gallery-header");
  header.append(element("h3", "", "Screenshot flipcards"), act("Refresh photos", "refreshScreenshots"));
  wrap.append(header);
  const options = element("details", "photo-options");
  options.append(element("summary", "", "Library folder and options"),
    element("p", "photo-directory", gallery?.directory || state.settings.screenshotDirectory || ""),
    act("Choose screenshot folder", "chooseScreenshotsDirectory"));
  const summary = element("p", "hint", gallery?.message || "Loading the screenshot folder...");
  summary.setAttribute("role", "status");
  const photos = gallery?.photos || [];
  if (!photos.length) { wrap.append(summary, options); return wrap; }
  const analysis = new Map((state.photoAnalysis || []).map(item => [item.id, item]));
  const search = element("input", "photo-search");
  Object.assign(search, { type: "search", placeholder: "Search filename, OCR text or tags", value: photoQuery });
  search.setAttribute("aria-label", "Find a photo");
  const sort = element("select", "photo-sort");
  sort.setAttribute("aria-label", "Sort screenshots");
  for (const [value, label] of [["newest", "Newest first"], ["relevance", "OCR / tag relevance"], ["analyzed", "Analyzed first"]]) {
    const option = element("option", "", label);
    option.value = value;
    sort.append(option);
  }
  sort.value = photoSort;
  const toolbar = element("div", "photo-toolbar");
  toolbar.append(search, sort);
  const preview = element("div", "photo-preview");
  const grid = element("div", "photo-grid");
  const pager = element("div", "surface-toolbar");
  let previewTrigger = null;
  const updatePreview = (reset = false) => {
    if (!reset && preview.dataset.photo === previewPhoto && preview.firstChild) return;
    preview.replaceChildren();
    preview.dataset.photo = previewPhoto;
    const photo = photos.find(item => item.id === previewPhoto);
    if (!photo) return;
    const image = imagePreview(media(photo.id), photo.name, "This photo cannot be decoded or is no longer available. Refresh the gallery.");
    preview.append(element("h4", "", photo.name), image,
      act("Open photo", "openScreenshot", { photoId: photo.id }),
      button("Close photo preview", () => {
        previewPhoto = "";
        updatePreview();
        const trigger = previewTrigger?.isConnected ? previewTrigger : Array.from(grid.querySelectorAll("[data-preview-photo]"))
          .find(control => control.dataset.previewPhoto === photo.id);
        (trigger || search).focus({ preventScroll: true });
      }));
  };
  const updateTiles = () => {
    const query = photoQuery.trim().toLocaleLowerCase();
    const ranked = photoSearchQuery === photoQuery && photoSearchResults ? new Map(photoSearchResults.map(item => [item.id, item])) : null;
    const filtered = photos.filter(item => !query || (ranked ? ranked.has(item.id) :
      [item.name, ...(analysis.get(item.id)?.tags || []), analysis.get(item.id)?.preview || ""].join(" ").toLocaleLowerCase().includes(query)));
    filtered.sort((a, b) => {
      if (photoSort === "relevance" && ranked) return (ranked.get(b.id)?.score || 0) - (ranked.get(a.id)?.score || 0) || new Date(b.modifiedAt) - new Date(a.modifiedAt);
      if (photoSort === "analyzed") return Number(!!analysis.get(b.id)) - Number(!!analysis.get(a.id)) || new Date(b.modifiedAt) - new Date(a.modifiedAt);
      return new Date(b.modifiedAt) - new Date(a.modifiedAt);
    });
    const pages = Math.max(1, Math.ceil(filtered.length / 48));
    photoPage = Math.min(photoPage, pages - 1);
    grid.replaceChildren();
    for (const photo of filtered.slice(photoPage * 48, (photoPage + 1) * 48)) {
      const card = element("article", "photo-card");
      card.dataset.flipped = String(photoFlips.has(photo.id));
      const evidence = analysis.get(photo.id);
      const tile = button("", async () => {
        if (pending) return;
        const reply = await run("selectPhoto", { photoId: photo.id });
        if (!reply) return;
        stageKey = "";
        renderCard();
        Array.from($("tool-face").querySelectorAll("[data-photo]")).find(item => item.dataset.photo === photo.id)?.focus({ preventScroll: true });
      }, { className: "photo-tile", enabled: !pending });
      tile.dataset.nativeAction = "available";
      tile.dataset.photo = photo.id;
      tile.title = photo.name;
      tile.setAttribute("aria-label", photo.name);
      tile.setAttribute("aria-pressed", String(selectedPhoto === photo.id));
      const image = element("img");
      Object.assign(image, { src: media(photo.id), alt: "", loading: "lazy", decoding: "async" });
      image.addEventListener("error", () => {
        image.replaceWith(element("span", "photo-unavailable", "Preview unavailable"));
      });
      tile.append(image, element("span", "photo-name", photo.name),
        element("small", "", new Date(photo.modifiedAt).toLocaleString()));
      tile.hidden = photoFlips.has(photo.id);
      const back = element("div", "photo-card-back");
      back.hidden = !photoFlips.has(photo.id);
      back.append(element("strong", "photo-name", photo.name),
        element("p", "hint", evidence ? `${evidence.status} · ${evidence.ocrCharacters || 0} OCR characters` : "Not analyzed yet"),
        element("p", "photo-tags", evidence?.tags?.length ? evidence.tags.join(" · ") : "No inferred tags saved"),
        element("p", "photo-excerpt", evidence?.preview || "Select this screenshot and use Extract full text / OCR to build its evidence."),
        element("small", "hint", evidence?.vision
          ? "Search uses lexical relevance. Vision support scores retain their own source below."
          : "These tags are lexical evidence, not identity or model confidence."));
      if (evidence?.vision) back.append(visionLayers(evidence.vision, true));
      else back.append(element("small", "hint", "Vision confidence review has not run for this image."));
      const rankedItem = ranked?.get(photo.id);
      if (rankedItem) back.append(element("small", "hint", `${rankedItem.method}: ${Number(rankedItem.score).toFixed(3)}`));
      back.append(act("Select screenshot", "selectPhoto", { photoId: photo.id }));
      const controls = element("div", "photo-card-actions");
      const previewButton = button("Preview", event => {
        previewTrigger = event.currentTarget;
        previewPhoto = photo.id;
        updatePreview(true);
        preview.querySelector(".image-viewport")?.focus({ preventScroll: true });
        preview.scrollIntoView({ block: "start" });
      });
      previewButton.dataset.previewPhoto = photo.id;
      controls.append(button(photoFlips.has(photo.id) ? "Image" : "Flip", () => {
        if (photoFlips.has(photo.id)) photoFlips.delete(photo.id); else photoFlips.add(photo.id);
        updateTiles();
      }, { className: "photo-flip" }), previewButton);
      card.append(tile, back, controls);
      grid.append(card);
    }
    if (!filtered.length) grid.append(element("p", "hint", "No matching photos."));
    pager.replaceChildren(element("span", "", `${filtered.length} photos - page ${photoPage + 1} of ${pages}`),
      button("Previous photos", () => { photoPage--; updateTiles(); }, { enabled: photoPage > 0 }),
      button("Next photos", () => { photoPage++; updateTiles(); }, { enabled: photoPage + 1 < pages }));
    updatePreview();
  };
  let searchTimer;
  search.addEventListener("input", () => {
    photoQuery = search.value;
    photoPage = 0;
    photoSearchResults = null;
    updateTiles();
    clearTimeout(searchTimer);
    if (!photoQuery.trim()) return;
    const query = photoQuery;
    searchTimer = setTimeout(async () => {
      try {
        const reply = await send("searchScreenshots", { query });
        if (photoQuery !== query || !search.isConnected) return;
        if (reply.error) throw new Error(reply.error);
        photoSearchQuery = query;
        photoSearchResults = reply.data || [];
        photoSort = "relevance";
        sort.value = photoSort;
        updateTiles();
      } catch (error) { summary.textContent = "OCR search unavailable: " + error.message; }
    }, 250);
  });
  sort.addEventListener("change", () => { photoSort = sort.value; photoPage = 0; updateTiles(); });
  wrap.append(toolbar, summary, grid, pager, options, preview);
  updateTiles();
  return wrap;
}

function audioPlayer(item) {
  const audio = element("audio", "track");
  Object.assign(audio, { controls: true, preload: "metadata", src: media(item.id) });
  audio.setAttribute("aria-label", item.name);
  return audio;
}

function subtitleSeconds(value) {
  const fields = value.replace(",", ".").split(":").map(Number);
  return fields.reduce((seconds, field) => seconds * 60 + field, 0);
}

function transcript(raw) {
  const chunks = raw.split(/\r?\n\s*\r?\n/);
  const cues = element("div", "item-list");
  for (const chunk of chunks) {
    const lines = chunk.split(/\r?\n/);
    const timestamp = lines.findIndex(line => /\d{2}:\d{2}[,.]\d+\s+-->/.test(line));
    if (timestamp < 0) continue;
    const time = lines[timestamp].trim().split(/\s+/)[0];
    const content = lines.slice(timestamp + 1).join("\n").trim();
    if (!content) continue;
    const cue = element("button", "cue");
    cue.type = "button";
    cue.append(element("time", "", time), element("span", "", content));
    cue.addEventListener("click", () => seek(subtitleSeconds(time)));
    cues.append(cue);
  }
  return cues.childElementCount ? cues : element("pre", "code", raw);
}


function batchSummary(report) {
  return `${report.completed ?? 0} completed · ${report.failed ?? 0} failed · ${report.skipped ?? 0} skipped · ${report.remaining ?? 0} remaining · ${report.total ?? 0} total`;
}

function connectedLibrariesSurface() {
  const libraries = state.connectedLibraries || [];
  const assets = state.libraryAssets || [];
  const wrap = element("section", "connected-libraries");
  wrap.setAttribute("aria-label", "Connected libraries");
  const header = element("div", "surface-toolbar");
  header.append(element("h3", "", "Connected libraries"), act("Scan connected libraries", "refreshLibraries"));
  wrap.append(header, element("p", "hint", "Screenshots, Videos and other connected folders share one source across Insights, Library, bitcube and Harvest. Scanning lists files; analysis runs only when requested."));
  if (state.settings.imageAnalysisMode === "vision") wrap.append(element("p", "hint", "Vision mode reviews one image per resumable batch. Local image/tag review can take several minutes; choose ocr mode in Settings for fast OCR-only batches."));
  const toolbar = element("div", "connected-toolbar");
  const chooser = element("select");
  chooser.setAttribute("aria-label", "Connected library");
  const all = element("option", "", "All connected libraries");
  all.value = "";
  chooser.append(all);
  for (const library of libraries) {
    const option = element("option", "", library.name);
    option.value = library.id;
    chooser.append(option);
  }
  if (!libraries.some(library => library.id === connectedLibraryId)) connectedLibraryId = "";
  chooser.value = connectedLibraryId;
  const search = element("input");
  Object.assign(search, { type: "search", placeholder: "Find a library asset", value: assetQuery });
  search.setAttribute("aria-label", "Find a library asset");
  toolbar.append(chooser, search);
  const details = element("div", "connected-details");
  const count = element("p", "hint");
  count.setAttribute("role", "status");
  const grid = element("div", "library-asset-grid");
  const pager = element("div", "surface-toolbar");
  function update() {
    details.replaceChildren();
    const visibleLibraries = libraries.filter(library => !connectedLibraryId || library.id === connectedLibraryId);
    for (const library of visibleLibraries) {
      const row = element("article", "connected-library");
      row.append(element("h4", "", library.name), element("code", "profile-path", library.path),
        element("p", "hint", [library.status, library.message, library.total != null ? library.total + " indexed files" : "",
          library.truncated ? "Listing truncated; not all files are shown." : ""].filter(Boolean).join(" · ")));
      const report = libraryBatches.get(library.id);
      if (report) {
        row.append(element("p", "library-batch", "Last batch · " + batchSummary(report)));
        if (report.reportPath) row.append(element("code", "profile-path", report.reportPath));
        if (Number(report.remaining) > 0) row.append(element("p", "hint", "This batch is partial. Files remain; choose Analyze next batch to continue."));
      }
      if (connectedLibraryId) row.append(act(Number(report?.remaining) > 0 ? "Analyze next batch" : "Analyze library batch", "decimateLibrary",
        { libraryId: library.id }, { enabled: assets.some(asset => asset.libraryId === library.id && asset.exists) }));
      details.append(row);
    }
    if (!libraries.length) details.append(element("p", "hint", "No connected library folders have been listed. Scan to discover the configured folders; no files are analyzed automatically."));
    if (!connectedLibraryId && libraries.length) details.append(element("p", "hint", "Choose one library above to analyze a bounded batch. Individual sources can be selected below."));
    const query = assetQuery.trim().toLocaleLowerCase();
    const matches = assets.filter(asset => (!connectedLibraryId || asset.libraryId === connectedLibraryId) &&
      (!query || `${asset.name} ${asset.path} ${asset.kind}`.toLocaleLowerCase().includes(query)));
    const pages = Math.max(1, Math.ceil(matches.length / 48));
    assetPage = Math.min(assetPage, pages - 1);
    count.textContent = `${matches.length} indexed assets · page ${assetPage + 1} of ${pages}`;
    grid.replaceChildren();
    for (const asset of matches.slice(assetPage * 48, (assetPage + 1) * 48)) {
      const tile = act("", "selectLibraryAsset", { assetId: asset.id }, { className: "library-asset", enabled: !!asset.exists });
      tile.dataset.asset = asset.id;
      tile.dataset.kind = asset.kind;
      tile.title = asset.path;
      tile.setAttribute("aria-label", "Select " + asset.name);
      tile.setAttribute("aria-pressed", String(source()?.id === asset.id || (!!asset.path && source()?.path === asset.path)));
      tile.append(element("span", "atomic-modality", asset.kind), element("strong", "", asset.name),
        element("small", "", asset.exists ? `${bytes(asset.bytes || 0)} · ${asset.analyzed ? "Analysis saved" : "Not analyzed"}` : "Source unavailable"));
      grid.append(tile);
    }
    if (!matches.length) grid.append(element("p", "hint", assets.length ? "No matching library assets." : "Scan connected libraries to list local sources, or choose a photo in Screenshot."));
    pager.replaceChildren(button("Previous assets", () => { assetPage--; update(); }, { enabled: assetPage > 0 }),
      button("Next assets", () => { assetPage++; update(); }, { enabled: assetPage + 1 < pages }));
  }
  chooser.addEventListener("change", () => { connectedLibraryId = chooser.value; assetPage = 0; update(); });
  search.addEventListener("input", () => { assetQuery = search.value; assetPage = 0; update(); });
  wrap.append(toolbar, details, count, grid, pager);
  update();
  return wrap;
}

function currentBitcube() {
  if (bitcubeAsset) return bitcubeAsset;
  const artifact = outputs("bitcube")[0];
  if (!artifact) return null;
  const preview = previews.get(artifact.id);
  if (!preview) return null;
  if (typeof preview === "object") return preview;
  try { return JSON.parse(preview); } catch { return null; }
}

function bitcubeSurface(item) {
  if (sourceKind(item) === "image") return visualBitcubeSurface(item);
  if (sourceKind(item) === "document") return empty("Document bitcube", "This source has no audio or image plane to map. Inspect its evidence-linked fields in Library.",
    button("Open Library", () => switchTab("library")));
  const hasAudio = !!(item?.media?.audioCodec);
  const asset = currentBitcube();
  if (!item?.exists) return empty("Inverse-HDR cube", "Open a recording and extract its audio track to build a bitcube.");
  if (!hasAudio) return empty("No audio track", "This recording has no audio to map into a bitcube.");
  if (!asset) {
    return empty("Inverse-HDR cube", "Build the gen-audio library_r3 cube to inspect signal, tonality, confidence and quality layers, plus the cube uid, revision and covered range.",
      act("Build bitcube", "bitcube", {}, { primary: true }));
  }
  const fields = asset.fields || {};
  const body = asset.body || {};
  const cube = asset.cube || {};
  const wrap = element("section", "bitcube-panel");
  const header = element("div");
  header.append(element("h3", "", cube.title || "Inverse-HDR cube"));
  const meta = element("dl", "bitcube-meta");
  const rows = [
    ["Cube uid", asset.uid || ""],
    ["Revision", String(fields.cube_revision ?? cube.cube_revision ?? "")],
    ["Covered range", (body.cube_covers_s != null ? Number(body.cube_covers_s).toFixed(3) + " s" : "") + (fields.covers_ms != null ? " · " + fields.covers_ms + " ms" : "")],
    ["Bins", "f×t " + (Array.isArray(body.cube_shape_f_t) ? body.cube_shape_f_t.join(" × ") : "—") + (body.bin_seconds != null ? " · " + Number(body.bin_seconds).toFixed(4) + " s/bin" : "")],
    ["inv_hdr", body.inv_hdr != null ? String(body.inv_hdr) : ""],
    ["layer_score", body.layer_score != null ? String(body.layer_score) : ""],
    ["layer_method", fields.layer_method || (cube.provenance && cube.provenance.layer_method) || "library_r3"]
  ];
  for (const [key, value] of rows) {
    if (!value) continue;
    const dt = element("dt", "", key);
    const dd = element("dd", "", value);
    meta.append(dt, dd);
  }
  wrap.append(header, meta);
  const layerWrap = element("div", "bitcube-layers");
  const layerStats = cube.layers || {};
  const layerAssets = Array.isArray(asset.layers) ? asset.layers : [];
  for (let i = 0; i < 4; i++) {
    const name = ["signal", "tonality", "confidence", "quality"][i];
    const stats = layerStats[name] || (layerAssets[i] && layerAssets[i].body) || {};
    const card = element("article", "bitcube-layer");
    card.append(element("h3", "", name));
    card.append(element("p", "", [
      stats.mean != null ? "mean " + Number(stats.mean).toFixed(3) : "",
      stats.p90 != null ? "p90 " + Number(stats.p90).toFixed(3) : "",
      stats.active_frac != null ? "active " + Number(stats.active_frac).toFixed(3) : ""
    ].filter(Boolean).join(" · ")));
    layerWrap.append(card);
  }
  wrap.append(layerWrap);
  const canvas = element("canvas", "bitcube-canvas");
  canvas.width = 720;
  canvas.height = 280;
  canvas.setAttribute("aria-label", "Bitcube point preview");
  wrap.append(canvas);
  const legend = element("div", "bitcube-legend");
  const colors = { signal: "#3373f2", tonality: "#26bf66", confidence: "#f28c1a", quality: "#f266bf" };
  for (const name of Object.keys(colors)) {
    const itemEl = element("span");
    const swatch = element("i");
    swatch.style.background = colors[name];
    itemEl.append(swatch, document.createTextNode(name));
    legend.append(itemEl);
  }
  wrap.append(legend);
  requestAnimationFrame(() => drawBitcube(canvas, cube.points_preview || []));
  return wrap;
}

function visualBitcubeSurface(item) {
  const asset = currentBitcube();
  if (!item.exists) return empty("Visual bitcube", "The selected image is unavailable.");
  if (!asset) return empty("Visual bitcube", "Measure the selected image’s RGB, x/y position and luminance locally. A still image has no voice or audio tonality.",
    act("Build visual bitcube", "bitcube", {}, { primary: true }));
  const cube = asset.cube || asset;
  const wrap = element("section", "bitcube-panel visual-bitcube");
  wrap.setAttribute("aria-label", "Measured image bitcube");
  const points = asset.pointsPreview || cube.points_preview || cube.pointsPreview || [];
  const axes = asset.axes || cube.axes;
  wrap.append(element("h3", "", "Visual bitcube"),
    element("p", "hint", "Color, luminance and edges come from the image. OmniParser regions come from the same analysis used by Screenshot and Insights."),
    facts([["Modality", "Image"], ["Dimensions", `${asset.width || cube.width || item.width || "?"} × ${asset.height || cube.height || item.height || "?"}`],
      ["Preview points", Array.isArray(points) ? points.length : 0]]));
  const meta = element("dl", "bitcube-meta");
  meta.append(element("dt", "", "Source SHA-256"), element("dd", "", asset.sourceSha256 || cube.sourceSha256 || cube.source_sha256 || cube.provenance?.sourceSha256 || item.sha256 || "Not supplied"),
    element("dt", "", "Measured axes"), element("dd", "", axes ? (typeof axes === "string" ? axes : JSON.stringify(axes)) : "x / y / luminance · RGB"));
  wrap.append(meta);
  const layers = element("div", "bitcube-layers");
  for (const name of ["rgb", "luminance", "saturation", "edge", "omniparser"]) {
    const measured = cube.layers?.[name];
    if (!measured) continue;
    const row = element("article", "bitcube-layer");
    row.append(element("h3", "", name), element("p", "hint", [measured.status, measured.unit, measured.method,
      measured.mean != null ? "mean " + Number(measured.mean).toFixed(4) : "",
      measured.regionCount != null ? measured.regionCount + " regions" : ""].filter(Boolean).join(" · ")));
    layers.append(row);
  }
  if (layers.childElementCount) wrap.append(layers);
  if (Array.isArray(points) && points.length) {
    const canvas = element("canvas", "bitcube-canvas");
    canvas.width = 720;
    canvas.height = 280;
    canvas.setAttribute("role", "img");
    canvas.setAttribute("aria-label", "Measured RGB points projected by image x, y and luminance");
    wrap.append(canvas);
    requestAnimationFrame(() => drawVisualBitcube(canvas, points, { width: cube.width || asset.width || item.width, height: cube.height || asset.height || item.height }));
  } else wrap.append(element("p", "hint", "No visual preview points were supplied. Inspect the saved cube JSON for the available measurements."));
  const details = element("details");
  details.append(element("summary", "", "Measured cube JSON"), element("pre", "code", JSON.stringify(asset, null, 2)));
  wrap.append(details);
  return wrap;
}

function drawVisualBitcube(canvas, points, item) {
  const ctx = canvas.getContext("2d");
  if (!ctx) return;
  ctx.fillStyle = "#0b0d11";
  ctx.fillRect(0, 0, canvas.width, canvas.height);
  const channel = (point, key, index) => Number(point[key] ?? point.rgb?.[index]);
  const rgbScale = points.some(point => ["r", "g", "b"].some((key, index) => channel(point, key, index) > 1)) ? 255 : 1;
  const pixelCoordinates = points.some(point => Number(point.x) > 1 || Number(point.y) > 1);
  const clamp = value => Math.min(1, Math.max(0, value));
  for (const point of points) {
    const x = Number(point.x), y = Number(point.y);
    const rgb = ["r", "g", "b"].map((key, index) => channel(point, key, index));
    if (![x, y, ...rgb].every(Number.isFinite)) continue;
    const luminance = Number(point.luminance ?? point.luma ?? point.z);
    const depth = Number.isFinite(luminance) ? clamp(luminance > 1 ? luminance / 255 : luminance) : 0;
    const px = clamp(pixelCoordinates ? x / Math.max(1, (item.width || 1) - 1) : x);
    const py = clamp(pixelCoordinates ? y / Math.max(1, (item.height || 1) - 1) : y);
    ctx.fillStyle = `rgb(${rgb.map(value => Math.round(clamp(value / rgbScale) * 255)).join(",")})`;
    ctx.beginPath();
    ctx.arc(24 + px * (canvas.width - 80) + depth * 25, 24 + py * (canvas.height - 65) - depth * 15, 2, 0, Math.PI * 2);
    ctx.fill();
  }
}

function drawBitcube(canvas, points) {
  const ctx = canvas.getContext("2d");
  if (!ctx) return;
  const width = canvas.width, height = canvas.height;
  ctx.fillStyle = "#0b0d11";
  ctx.fillRect(0, 0, width, height);
  const pad = 24;
  for (const point of points) {
    const x = pad + (Number(point.t) || 0) * (width - pad * 2);
    const y = height - pad - (Number(point.f) || 0) * (height - pad * 2);
    const depth = Number(point.z) || 0;
    const radius = 1.2 + depth * 1.8;
    ctx.fillStyle = "rgba(" + Math.round((point.r || 0) * 255) + "," + Math.round((point.g || 0) * 255) + "," + Math.round((point.b || 0) * 255) + "," + (point.a != null ? point.a : 0.8) + ")";
    ctx.beginPath();
    ctx.arc(x, y + (0.5 - depth) * 18, radius, 0, Math.PI * 2);
    ctx.fill();
  }
}

function atomicLibrarySurface() {
  if (!atomicLibrary || !Array.isArray(atomicLibrary.cards)) {
    return empty("Atomic Library", "Run full decimation in Insights to distill source-linked cards for visual frames, speech and document fields.",
      outputs("atomicLibrary").length ? act("Load library", "library", {}, { primary: true }) : button("Open Insights", () => switchTab("insights")));
  }
  const wrap = element("section", "atomic-library");
  const toolbar = element("div", "atomic-toolbar");
  const search = element("input");
  Object.assign(search, { type: "search", value: atomicQuery, placeholder: "Find a schema, tag, field or phrase" });
  search.setAttribute("aria-label", "Search atomic library");
  const modality = element("select");
  modality.setAttribute("aria-label", "Filter card modality");
  for (const value of ["all", "image", "video", "audio", "document"]) {
    const option = element("option", "", value === "all" ? "All modalities" : value[0].toUpperCase() + value.slice(1));
    option.value = value;
    modality.append(option);
  }
  modality.value = atomicModality;
  const count = element("p", "hint");
  count.setAttribute("role", "status");
  const grid = element("div", "atomic-grid");
  const pager = element("div", "surface-toolbar");
  function updateCards() {
    const query = atomicQuery.trim().toLocaleLowerCase();
    const matches = atomicLibrary.cards.filter(card => (atomicModality === "all" || card.modality === atomicModality) && (!query || JSON.stringify(card).toLocaleLowerCase().includes(query)));
    const pages = Math.max(1, Math.ceil(matches.length / 24));
    atomicPage = Math.min(atomicPage, pages - 1);
    const visible = matches.slice(atomicPage * 24, (atomicPage + 1) * 24);
    count.textContent = matches.length + " of " + atomicLibrary.cards.length + " atomic cards · " + "source-linked, with explicit unknowns";
    grid.replaceChildren(...visible.map(atomicCard));
    if (!visible.length) grid.append(element("p", "hint", "No cards match these filters."));
    pager.replaceChildren(button("Previous", () => { atomicPage--; updateCards(); }, { enabled: atomicPage > 0 }),
      element("span", "", "Page " + (atomicPage + 1) + " of " + pages),
      button("Next", () => { atomicPage++; updateCards(); }, { enabled: atomicPage + 1 < pages }));
  }
  search.addEventListener("input", () => { atomicQuery = search.value; atomicPage = 0; updateCards(); });
  modality.addEventListener("change", () => { atomicModality = modality.value; atomicPage = 0; updateCards(); });
  toolbar.append(search, modality);
  wrap.append(toolbar, count, grid, pager);
  updateCards();
  return wrap;
}

function atomicCard(card) {
  const tile = element("article", "atomic-card");
  const head = element("div", "atomic-card-head");
  head.append(element("span", "atomic-modality", card.modality || "unknown"), element("span", "hint", card.kind || "schema"));
  const title = element("h3", "", card.title || card.id || "Untitled card");
  const body = element("div", "atomic-card-body");
  const toggle = button("", () => { atomicFlips.has(card.id) ? atomicFlips.delete(card.id) : atomicFlips.add(card.id); show(); });
  const actions = element("div", "atomic-actions");
  actions.append(toggle);
  const seconds = Number(card.startSeconds ?? card.evidence?.startSeconds);
  if (Number.isFinite(seconds) && !["document", "image"].includes(card.modality)) actions.append(button("Source " + clock(seconds), () => seek(seconds), { enabled: !!video()?.exists }));
  if (card.modality === "image") actions.append(act("Open source image", "openSource", {}, { enabled: !!source()?.exists }));
  const formatValue = value => value == null ? "Unknown" : typeof value === "object" ? JSON.stringify(value) : String(value);
  function show() {
    const back = atomicFlips.has(card.id);
    toggle.textContent = back ? "Show card" : "Flip: JSON & evidence";
    toggle.setAttribute("aria-expanded", String(back));
    tile.dataset.flipped = String(back);
    if (back) {
      body.replaceChildren(element("p", "hint", "Atomic card instance · includes schema fields, provenance and source evidence"), element("pre", "code atomic-json", JSON.stringify(card, null, 2)));
      return;
    }
    const nodes = [];
    const evidencePath = card.evidence?.path || "";
    const normalizePath = path => String(path || "").replace(/\\/g, "/").toLowerCase();
    const images = outputs("frame", "screenshot");
    const exact = evidencePath && state.artifactPaths
      ? images.find(image => normalizePath(state.artifactPaths[image.id]) === normalizePath(evidencePath)) : null;
    const basenameMatches = images.filter(image => image.name === evidencePath.split(/[\\/]/).pop());
    const preview = exact || (!state.artifactPaths && basenameMatches.length === 1 ? basenameMatches[0] : null) ||
      (sourceKind() === "image" && evidencePath && normalizePath(source()?.path) === normalizePath(evidencePath) ? source() : null);
    if (preview) {
      const image = element("img", "atomic-preview");
      Object.assign(image, { src: media(preview.id), alt: "Source image for " + (card.title || "this card"), loading: "lazy" });
      nodes.push(image);
    }
    const tags = element("div", "atomic-tags");
    for (const tag of (Array.isArray(card.tags) ? card.tags : []).slice(0, 10)) tags.append(element("span", "", tag));
    if (tags.children.length) nodes.push(tags);
    const attrs = Object.entries(card.attributes || {});
    const measured = attrs.filter(([, value]) => value != null && value !== "unknown" && !(typeof value === "object" && ["unknown", "unavailable-or-empty"].includes(value.status)));
    if (measured.length) {
      const list = element("dl", "atomic-attributes");
      for (const [key, value] of measured.slice(0, 5)) {
        const row = element("div");
        const label = key.replace(/([a-z])([A-Z])/g, "$1 $2");
        const wrapped = value && typeof value === "object" && "status" in value;
        row.append(element("dt", "", label + (wrapped ? " · " + value.status : "")),
          element("dd", "", formatValue(wrapped ? value.value : value)));
        list.append(row);
      }
      nodes.push(list);
    }
    const unknownCount = attrs.length - measured.length;
    if (unknownCount) nodes.push(element("p", "hint", unknownCount + (unknownCount === 1 ? " attribute unavailable" : " attributes unavailable") + " · inspect the reverse for details"));
    nodes.push(element("p", "atomic-evidence", card.provenance?.method || card.provenance?.type || "See provenance on reverse"));
    body.replaceChildren(...nodes);
  }
  tile.append(head, title, body, actions);
  show();
  return tile;
}

function voiceTime(seconds) {
  const milliseconds = Math.round(seconds * 1000);
  return clock(Math.floor(milliseconds / 1000)) + "." + String(milliseconds % 1000).padStart(3, "0");
}

function voiceRange(turn) {
  return voiceTime(turn.startSeconds) + " – " + voiceTime(turn.endSeconds);
}

function playAgentVoiceTurn(voice, index, returnTab = active) {
  const turn = voice.turns[index];
  if (turn) seek(turn.startSeconds, { voice, turn, index, returnTab });
}

function configureVoiceSlice(player, turn) {
  const start = () => Math.min(turn.startSeconds, player.duration || turn.startSeconds);
  const end = () => Math.min(turn.endSeconds, player.duration || turn.endSeconds);
  let stopTimer;
  const cancelStop = () => clearTimeout(stopTimer);
  const scheduleStop = () => {
    cancelStop();
    if (player.paused || player.seeking || !player.isConnected) return;
    const remaining = end() - player.currentTime;
    if (remaining <= 0) {
      player.pause();
      player.currentTime = end();
    } else {
      stopTimer = setTimeout(scheduleStop, Math.max(16, remaining * 1000 / player.playbackRate));
    }
  };
  player.addEventListener("play", () => {
    if (player.currentTime < start() || player.currentTime >= end()) player.currentTime = start();
    scheduleStop();
  });
  player.addEventListener("seeking", cancelStop);
  player.addEventListener("seeked", () => {
    if (!player.paused && player.currentTime < start()) player.currentTime = start();
    else scheduleStop();
  });
  player.addEventListener("pause", cancelStop);
  player.addEventListener("timeupdate", scheduleStop);
  player.addEventListener("ratechange", scheduleStop);
  player.addEventListener("loadedmetadata", () => {
    if (!player.isConnected || end() <= start()) return;
    const play = () => {
      if (player.isConnected) player.play().catch(() => {});
    };
    if (Math.abs(player.currentTime - start()) < 0.001) play();
    else {
      player.addEventListener("seeked", play, { once: true });
      player.currentTime = start();
    }
  }, { once: true });
}

function voiceSliceControls(slice) {
  const controls = element("section", "voice-slice-controls");
  controls.setAttribute("aria-label", "Agent voice appearance");
  const description = element("p", "hint",
    "Appearance " + (slice.index + 1) + " of " + slice.voice.turns.length + " · " + voiceRange(slice.turn));
  const actions = element("div", "voice-actions");
  actions.append(button("Previous appearance", () => playAgentVoiceTurn(slice.voice, slice.index - 1, slice.returnTab),
      { enabled: slice.index > 0 }),
    button("Next appearance", () => playAgentVoiceTurn(slice.voice, slice.index + 1, slice.returnTab),
      { enabled: slice.index + 1 < slice.voice.turns.length }),
    button("Return to Agent Voices", () => {
      switchTab(slice.returnTab);
      const card = $("agent-voice-" + slice.voice.id);
      card?.scrollIntoView({ block: "nearest" });
      card?.querySelector(".voice-flip")?.focus({ preventScroll: true });
    }),
    button("Full recording", () => seek($("player")?.currentTime ?? slice.turn.startSeconds)));
  controls.append(element("h3", "", slice.voice.alias), description, actions);
  return controls;
}

function agentVoiceTile(voice, item, displayDuration) {
  const tile = element("article", "voice-tile");
  tile.id = "agent-voice-" + voice.id;
  const title = element("h4", "", voice.alias);
  const preview = outputs("agentVoice").find(output => output.id === voice.artifactId);
  const summary = element("p", "hint", voice.turns.length + (voice.turns.length === 1 ? " appearance" : " appearances") +
    " · " + clock(voice.durationSeconds) + " total");
  if (voice.durationSeconds < 3) summary.append(element("span", "voice-brief", "Brief detection"));
  const timeline = element("div", "voice-timeline");
  timeline.setAttribute("aria-hidden", "true");
  if (displayDuration > 0) {
    for (const turn of voice.turns) {
      const segment = element("i");
      segment.style.left = 100 * turn.startSeconds / displayDuration + "%";
      segment.style.width = 100 * (turn.endSeconds - turn.startSeconds) / displayDuration + "%";
      timeline.append(segment);
    }
  }
  const body = element("div", "voice-tile-body");
  body.id = "agent-voice-content-" + voice.id;
  const flip = button("", () => {
    if (agentVoiceFlips.has(voice.id)) agentVoiceFlips.delete(voice.id);
    else agentVoiceFlips.add(voice.id);
    show();
  }, { className: "voice-flip" });
  flip.setAttribute("aria-controls", body.id);
  const showTimeline = () => {
    const pageSize = 8;
    const pageCount = Math.ceil(voice.turns.length / pageSize);
    const page = Math.min(agentVoicePages.get(voice.id) || 0, Math.max(0, pageCount - 1));
    const list = element("ol", "voice-appearances");
    list.start = page * pageSize + 1;
    for (const [offset, turn] of voice.turns.slice(page * pageSize, (page + 1) * pageSize).entries()) {
      const index = page * pageSize + offset;
      const row = element("li");
      row.append(button(voiceRange(turn), () => playAgentVoiceTurn(voice, index), { enabled: !!item?.exists }));
      list.append(row);
    }
    const children = [element("p", "hint", "Play a source appearance"), list];
    if (pageCount > 1) {
      const go = value => { agentVoicePages.set(voice.id, value); show(); };
      const pager = element("div", "voice-actions voice-pager");
      pager.append(button("Previous page", () => go(page - 1), { enabled: page > 0 }),
        element("span", "hint", (page + 1) + " of " + pageCount),
        button("Next page", () => go(page + 1), { enabled: page + 1 < pageCount }));
      children.push(pager);
    }
    if (preview) children.push(act("Save speaker WAV", "exportArtifact", { artifactId: preview.id }));
    body.replaceChildren(...children);
  };
  function show() {
    const back = agentVoiceFlips.has(voice.id);
    tile.dataset.flipped = String(back);
    flip.textContent = back ? "Show audio preview" : "Flip to appearances";
    flip.setAttribute("aria-expanded", String(back));
    flip.setAttribute("aria-label", flip.textContent + " for " + voice.alias);
    if (back) showTimeline();
    else if (preview) {
      const audio = audioPlayer(preview);
      audio.preload = "none";
      audio.setAttribute("aria-label", "Combined source excerpts for " + voice.alias);
      audio.addEventListener("play", () => {
        $("tool-face").querySelectorAll("audio").forEach(other => { if (other !== audio) other.pause(); });
      });
      body.replaceChildren(element("p", "hint", "Combined source excerpts"), audio);
    } else body.replaceChildren(element("p", "hint", "Source excerpts are unavailable."));
  }
  tile.append(title, summary, timeline, body, flip);
  show();
  return tile;
}

function agentVoicesSurface(item) {
  const section = element("section", "agent-voices");
  section.id = "agent-voices";
  section.setAttribute("aria-labelledby", "agent-voices-title");
  const heading = element("h3", "", "Agent Voices");
  heading.id = "agent-voices-title";
  const detected = [...(agentVoiceManifest?.voices || [])].sort((a, b) => b.durationSeconds - a.durationSeconds);
  const canDetect = !!item?.exists && (!item.media || !!item.media.audioCodec);
  const header = element("div", "voice-actions agent-voices-header");
  header.append(heading);
  if (canDetect) header.append(act(detected.length ? "Detect again" : "Detect agent voices", "detectAgentVoices", {},
    { primary: !detected.length }));
  section.append(header);
  if (agentVoiceError) {
    const error = element("p", "voice-error", agentVoiceError);
    error.setAttribute("role", "alert");
    section.append(error);
  }
  if (!detected.length) {
    let message = "Open a recording with audio to detect its speakers.";
    if (item?.exists && !canDetect) message = "This recording has no audio track.";
    else if (agentVoiceManifest) message = "No speaker voices were detected.";
    else if (outputs("agentVoices").length) message = "Load the saved speaker timeline and excerpts.";
    else if (canDetect) message = "Group speech by speaker and assign each voice a fictional alias.";
    section.append(element("p", "hint", message));
    if (!agentVoiceManifest && outputs("agentVoices").length) {
      section.append(act("Load agent voices", "agentVoices"));
    }
    return section;
  }
  section.append(element("p", "hint", detected.length + (detected.length === 1 ? " detected speaker group" : " detected speaker groups") +
    " with fictional aliases. Brief groups may be fragments of another speaker or contain overlapping speech."));
  const grid = element("div", "voice-grid");
  const duration = agentVoiceManifest.durationSeconds || item?.media?.duration || 0;
  grid.append(...detected.map(voice => agentVoiceTile(voice, item, duration)));
  section.append(grid);
  return section;
}

function renderFront(item) {
  const face = $("tool-face");
  const kind = sourceKind(item);
  const key = [active, sourceKey(), item?.exists, item?.width, item?.height, item?.bytes, item?.sha256, clipPreview, ...state.artifacts.map(output => output.id),
    capabilities.length, voices.length, previews.size, libraryRevision, bitcubeRevision, JSON.stringify(item?.media),
    active === "settings" ? JSON.stringify(state.settings) : "", active === "screenshot" ? JSON.stringify(state.screenshotGallery) : "",
    ["transcript", "insights", "voices"].includes(active) ? selectedOutput : "",
    ["agents", "voices"].includes(active) ? agentVoiceRevision : "", voiceSlice?.voice.id, voiceSlice?.index,
    active === "library" || !item ? JSON.stringify([state.connectedLibraries, state.libraryAssets, connectedRevision]) : "",
    active === "screenshot" ? selectedPhoto : ""].join(":");
  // Keep the native media element stable when a command returns the same view.
  if (key === stageKey) return;
  stageKey = key;
  pauseMedia();
  const list = (...kinds) => outputList(outputs(...kinds));
  let contents;
  switch (active) {
    case "video": {
      const clips = outputs("clip");
      contents = voiceSlice ? [voiceSliceControls(voiceSlice), videoSurface(item)] : [videoSurface(item)];
      if (clips.length && !voiceSlice) {
        const line = element("div", "surface-toolbar");
        line.append(element("span", "", clipPreview ? "Clip preview" : "Source recording"));
        if (clipPreview) line.append(button("Back to source", () => { clipPreview = ""; renderFront(item); }));
        contents.push(line);
      }
      break;
    }
    case "screenshot": {
      const images = outputs("frame", "screenshot");
      contents = images.length ? [outputList(images, { frames: true })] : [];
      contents.unshift(photoGallery());
      const text = kind === "image" && outputs("imageText", "ocr").find(output => /\.txt$/i.test(output.name));
      if (text && previews.has(text.id)) {
        const extracted = element("section", "screenshot-text");
        extracted.setAttribute("aria-label", "Extracted screenshot text");
        extracted.append(element("h3", "", "Extracted screenshot text"),
          element("p", "hint", "Local OCR output; review recognition accuracy. Open or save the text file for the complete extraction."),
          element("pre", "code", previews.get(text.id) || "No text was recognised. See the analysis report for OCR availability."));
        contents.unshift(extracted);
      }
      break;
    }
    case "audio": {
      if (kind && kind !== "video") {
        contents = [empty("Audio track", kind === "image" ? "No audio track in a still image" : "No audio track in a document")];
        break;
      }
      const wave = outputs("audio")[0];
      const spectrum = outputs("spectrogram")[0];
      contents = [];
      if (wave) contents.push(audioPlayer(wave));
      if (spectrum) {
        const image = element("img", "art-preview");
        Object.assign(image, { src: media(spectrum.id), alt: "Spectrogram showing audio frequencies over time" });
        contents.push(image);
      }
      if (!contents.length) contents.push(empty("Audio track", "Extract a WAV or generate a spectrogram from the recording."));
      else contents.push(list("audio", "spectrogram"));
      break;
    }
    case "transcript": {
      const textual = kind === "image" || kind === "document";
      const kinds = textual ? ["imageText", "ocr", "documentText"] : ["transcript"];
      const captions = outputs(...kinds);
      const chosen = captions.find(value => value.id === selectedOutput) || captions[0];
      contents = chosen ? [list(...kinds)] : [empty(textual ? "Source text" : "Transcript",
        textual ? "Run local source analysis to extract available text. OCR availability and empty results are reported explicitly." : "Attach captions, extract an embedded subtitle track, or transcribe locally.")];
      if (chosen) {
        if (previews.has(chosen.id)) contents.push(textual ? element("pre", "code", previews.get(chosen.id)) : transcript(previews.get(chosen.id)));
        else contents.push(act(textual ? "View source text" : "View transcript", "readArtifact", { artifactId: chosen.id }));
      }
      break;
    }
    case "agents": {
      const stages = kind === "image" ? [
        ["Image inspector", !!(item?.width && item?.height), "Measured dimensions, byte size and source hash"],
        ["Image text worker", !!outputs("imageText", "ocr").length, "Local OCR; unavailable or empty text is not invented"],
        ["Visual indexer", !!outputs("atomicLibrary").length, "Evidence-linked image cards and measured colors"],
        ["Visual cube worker", !!outputs("bitcube").length, "Measured RGB, x/y position and luminance; no audio layers"],
        ["Harvest packager", !!outputs().length, "Original image and generated reports available to bundle"]
      ] : kind === "document" ? [
        ["Document worker", !!outputs("atomicLibrary").length, "Extracted document fields with explicit unknowns"],
        ["Harvest packager", !!outputs().length, "Original document and generated reports available to bundle"]
      ] : [
        ["Media inspector", !!item?.media, "Track metadata and source duration"],
        ["Transcript worker", !!outputs("transcript").length, "Local Whisper or attached captions; no speaker identity inference"],
        ["Visual sampler", !!outputs("frame", "screenshot").length, "Source-time scene frames and measured colors"],
        ["Semantic indexer", !!outputs("atomicLibrary").length, "Evidence-linked atomic schemas, lexical tags and bitdot layers"],
        ["Harvest packager", !!outputs().length, "Source and derived artifacts available to bundle"]
      ];
      const pipeline = element("div", "pipeline-stages");
      for (const [name, ready, description] of stages) {
        const row = element("article", "capability");
        row.append(element("strong", "", name), element("small", ready ? "stage-ready" : "", ready ? "Output available" : "Not produced yet"), element("p", "hint", description));
        pipeline.append(row);
      }
      contents = [element("h3", "", "Local processing pipeline"), pipeline];
      if (kind === "video" || !item) contents.push(agentVoicesSurface(item));
      if (capabilities.length) {
        const catalog = element("div", "item-list");
        for (const capability of capabilities) {
          const row = element("article", "capability");
          row.append(element("strong", "", capability.displayName), element("small", "", capability.kind + " · " + capability.status), element("p", "hint", capability.description));
          catalog.append(row);
        }
        contents.push(element("h3", "", "Native capability catalog"), catalog);
      }
      break;
    }
    case "bitcube": {
      contents = [bitcubeSurface(item)];
      break;
    }
    case "library": {
      const heading = element("h3", "", "Selected source · atomic cards");
      heading.id = "atomic-cards-heading";
      heading.tabIndex = -1;
      contents = [connectedLibrariesSurface(), heading, atomicLibrarySurface()];
      break;
    }
    case "voices": {
      if (kind && kind !== "video") {
        contents = [empty("Agent Voices", kind === "image" ? "No audio track in a still image" : "No audio track in a document")];
        break;
      }
      const narration = outputs("voice")[0];
      contents = [agentVoicesSurface(item)];
      if (narration) {
        const selected = outputs("voice").find(value => value.id === selectedOutput) || narration;
        contents.push(element("h3", "", "Script narration"), audioPlayer(selected), list("voice"));
      }
      break;
    }
    case "insights": {
      const info = item?.media;
      contents = !info ? [empty("Source insights", "Select a screenshot, video or document to inspect metadata and generate local evidence-linked reports.")] :
        [facts([["Duration", clock(info.duration)], ["Video", (info.videoCodec || "").toUpperCase()], ["Frame size", info.width + " × " + info.height],
          ["Audio", info.audioCodec || "No audio track"], ["Subtitles", info.subtitleStreams], ["Size", bytes(info.bytes)]])];
      if (kind === "image" || kind === "document") {
        const rows = [["Source type", kind], ["Size", bytes(item.bytes || 0)], ["Availability", item.exists ? "Available" : "Unavailable"]];
        if (kind === "image") rows.push(["Dimensions", item.width && item.height ? `${item.width} × ${item.height}` : "Not measured"]);
        rows.push(["SHA-256", item.sha256 || "Not measured"], ["Source path", item.path || "Not supplied"]);
        contents = [facts(rows)];
        if (kind === "image" && item.exists) contents.push(sourceImage(item));
        if (kind === "image") contents.push(visionLayers(item.vision));
      }
      if (outputs("ocr", "imageText", "runbook", "semanticReport", "bitdot", "atomicLibrary", "systemSpecs").length) {
        contents.push(list("ocr", "imageText", "runbook", "semanticReport", "bitdot", "atomicLibrary", "systemSpecs"));
        if (previews.has(selectedOutput)) contents.push(element("pre", "code", previews.get(selectedOutput)));
      }
      break;
    }
    case "harvest":
      contents = harvestResult ? [
        facts([
          ["Grade", `${harvestResult.grade} (${Number(harvestResult.averageGrade).toFixed(1)}/100)`],
          ["Files", `${harvestResult.completed} completed · ${harvestResult.partial} partial · ${harvestResult.failed} failed`],
          ["Similarity", `${harvestResult.similarityGroups} groups`],
          ["Workspace", harvestResult.workspace],
          ["Bundle", harvestResult.bundlePath]
        ]),
        element("p", "hint", (harvestResult.observations || []).join(" ")),
        element("pre", "code", JSON.stringify({
          semanticModel: harvestResult.semanticModelPath,
          uiGrid: harvestResult.uiGridPath,
          similarity: harvestResult.similarityPath,
          patterns: harvestResult.patternsPath,
          manifest: harvestResult.manifestPath,
          refinements: harvestResult.refinements || []
        }, null, 2))
      ] : outputs().length ? [list()] :
        [empty("Harvest outputs", "Analyze and package a selected source, or harvest the configured screenshot/picture folder into a semantic workspace bundle.")];
      if (item) contents.unshift(facts([["Selected source", item.name], ["Type", kind], ["Path", item.path || "See source card"]]));
      break;
    case "settings":
      const layout = element("section", "settings-layout");
      layout.setAttribute("aria-label", "Yumlog local tool settings");
      const dock = element("aside", "settings-dock");
      dock.setAttribute("aria-label", "Settings categories");
      const search = element("input", "settings-search");
      search.type = "search";
      search.placeholder = "Search settings";
      search.setAttribute("aria-label", "Search settings");
      const nav = element("nav", "settings-nav");
      nav.append(element("span", "settings-dock-label", "Categories"));
      const page = element("div", "settings-page");
      const titlebar = element("header", "settings-page-header");
      const pageHeading = element("div", "settings-page-heading");
      pageHeading.append(element("h2", "", "Local tool settings"));
      const settingsActions = element("div", "settings-actions");
      settingsActions.append(act("Auto-detect", "detectLocalTools"),
        act("Save settings", "saveSettings", settingsPayload, { primary: true }));
      titlebar.append(pageHeading, settingsActions);
      for (const [title, definitions] of settingsDefinitions) {
        const group = element("section", "settings-group");
        group.id = "settings-group-" + title.toLocaleLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "");
        const groupTitle = element("h3", "", title);
        group.append(groupTitle);
        const grid = element("div", "settings-fields");
        for (const [key, text] of definitions) {
          const suggestions = localToolDetection?.candidates?.[key] || [];
          const input = field(text, key, state.settings[key] || "", key === "imageAnalysisMode"
            ? { options: ["ocr", "vision"] } : { suggestions });
          input.input.id = "setting-" + key;
          input.wrapper.classList.add("settings-setting");
          input.wrapper.dataset.search = (title + " " + text + " " + key).toLocaleLowerCase();
          grid.append(input.wrapper);
        }
        group.append(grid);
        page.append(group);
        const jump = button(title, () => group.scrollIntoView({ block: "start", behavior: "smooth" }));
        jump.className = "settings-nav-button";
        nav.append(jump);
      }
      const noResults = element("p", "settings-no-results", "No settings match your search.");
      noResults.hidden = true;
      search.addEventListener("input", () => {
        const query = search.value.trim().toLocaleLowerCase();
        let visible = 0;
        for (const group of page.querySelectorAll(".settings-group")) {
          let groupVisible = 0;
          group.querySelectorAll(".settings-setting").forEach(setting => {
            const match = !query || setting.dataset.search.includes(query);
            setting.hidden = !match;
            if (match) groupVisible++;
          });
          group.hidden = groupVisible === 0;
          visible += groupVisible;
        }
        noResults.hidden = visible > 0;
        if (query) page.scrollTop = 0;
      });
      const identity = element("div", "settings-dock-identity");
      identity.append(element("strong", "", "Yumlog"), element("span", "hint", "Local workspace"));
      dock.append(identity, search, nav);
      page.prepend(titlebar);
      page.append(noResults);
      layout.append(dock, page);
      contents = [layout];
      break;
  }
  if (!item && !["library", "screenshot", "settings"].includes(active)) contents.unshift(connectedLibrariesSurface());
  face.replaceChildren(...contents);
}

function renderBack() {
  const face = $("paperboy-face");
  const card = state.paperboy;
  if (!card) {
    face.replaceChildren();
    return;
  }
  const layer = card.flipcard.tabs.find(tab => tab.key === active) || { role: "atomic-library", inputs: [], outputs: [] };
  const code = element("pre", "code", JSON.stringify(card, null, 2));
  const details = element("details");
  details.append(element("summary", "", "Full card JSON"), code);
  face.replaceChildren(element("h3", "", card.title),
    facts([["State", ({ ready: "Ready", completed: "Analysis saved", partial: "Partial analysis",
      "not-analyzed": "Not analyzed", "not-supported": "Unsupported source", failed: "Analysis failed" })[card.liveTileState] || "Source unavailable"],
      ["Outputs", card.artifacts.filter(item => item.exists).length], ["Size", card.flipcard.size]]),
    element("h3", "", backLabels[active]),
    facts([["Role", layer.role], ["Inputs", layer.inputs.join(", ")], ["Outputs", layer.outputs.join(", ")]]),
    details);
  if (card.vision || source()?.vision) face.insertBefore(visionLayers(card.vision || source().vision), details);
}

function visionLayers(vision, compact = false) {
  const section = element("section", "vision-layers" + (compact ? " compact" : ""));
  section.setAttribute("aria-label", "Image confidence and provenance");
  section.append(element(compact ? "h5" : "h3", "", "Vision confidence layers"));
  if (!vision) {
    section.append(element("p", "hint", "No model review is saved. OCR word-match confidence, parser detection scores and local-model support ratings are separate."));
    return section;
  }
  section.append(element("p", "hint", "Analysis: " + (vision.status || "unknown")));
  const tags = Array.isArray(vision.tags) ? vision.tags : [];
  const reviewed = tags.filter(tag => Number.isFinite(tag.confidence?.score));
  const sourceFor = (source) => tag => tag.observations?.some(observation => observation.source === source);
  const omniCount = tags.filter(sourceFor("omniparser")).length;
  const ocrCount = tags.filter(tag =>
    tag.observations?.some(observation => ["windows-ai-ocr", "windows-media-ocr"].includes(observation.source))).length;
  const reviewCount = tags.filter(sourceFor("local-model-review")).length;
  const reviewScores = reviewed.map(tag => tag.confidence.score).filter(Number.isFinite);
  const reviewAverage = reviewScores.length ? reviewScores.reduce((sum, value) => sum + value, 0) / reviewScores.length : null;
  const reflection = vision.reflection || {};
  const agreement = reflection.providerAgreement || {};
  const comparison = reflection.providerComparison || {};
  const changed = reviewed.filter(tag => {
    const original = tag.observations?.find(observation => observation.source !== "local-model-review");
    const review = tag.observations?.find(observation => observation.source === "local-model-review");
    return original && review && String(original.label || "").trim().toLocaleLowerCase() !==
      String(review.label || "").trim().toLocaleLowerCase();
  });
  const vague = reviewed.filter(tag =>
    /^(unanswerable|unknown|unclear|not visible|no visible support|a? ?blurry image(?: or logo)?|generic (?:image|object|logo|icon))\.?$/i
      .test(tag.observations?.find(observation => observation.source === "local-model-review")?.label || ""));
  section.append(
    element(compact ? "h6" : "h4", "", "Provider evaluation: OmniParser vs local vision model"),
    facts([
      ["OmniParser", `${comparison.omniParserRegions ?? omniCount} regions · ${comparison.omniExposedScores ?? 0} exposed scores`],
      ["Native OCR", `${comparison.ocrWordRegions ?? ocrCount} word regions · exact text evidence`],
      ["Local VLM", `${comparison.localModelReviews ?? reviewCount} reviews · ${reviewAverage == null ? "no score" : reviewAverage.toFixed(3) + " avg support"}`],
      ["Label changes", `${comparison.reviewLabelChanges ?? changed.length} of ${reviewCount}`],
      ["OCR/Omni overlap", `${agreement.exactAgreements ?? 0} exact of ${agreement.spatialCandidates ?? 0}`],
      ["Calibrated accuracy", "Not available"]
    ]),
    element("p", "hint",
      "Use OmniParser for region bounds and roles; use native OCR for exact text; use the local vision model only as an uncalibrated semantic second opinion. " +
      `It reviewed ${vision.review?.acceptedReviews ?? reviewCount} of ${vision.review?.eligibleTagCount ?? reviewCount} eligible OmniParser regions, ` +
      `while ${vision.review?.unreviewedOcrCount ?? 0} separate OCR regions remained outside that review.`),
    element("p", "hint",
      `Current evaluation: ${agreement.exactAgreements ?? 0} exact OCR/Omni text agreements and ${agreement.labelDisagreements ?? 0} disagreements. ` +
      "Disagreement can reflect word-vs-region granularity, but it is not evidence of calibrated model accuracy."));
  if (vague.length) {
    const warning = element("p", "provider-warning",
      `${vague.length} high-confidence generic review label${vague.length === 1 ? "" : "s"} require correction or rejection: ` +
      vague.slice(0, 4).map(tag => tag.label).join(", "));
    section.append(warning);
  }
  if (changed.length && !compact) {
    const changes = element("details", "provider-changes");
    changes.append(element("summary", "", `Local VLM changed ${changed.length} provider labels`));
    for (const tag of changed.slice(0, 20)) {
      const original = tag.observations.find(observation => observation.source !== "local-model-review");
      const review = tag.observations.find(observation => observation.source === "local-model-review");
      const row = element("article", "vision-tag provider-change");
      row.append(element("strong", "", review.label || tag.label),
        element("small", "", `Omni/OCR: ${original.label || "unlabeled"} → VLM: ${review.label || "omitted"}`),
        element("span", "vision-score", `Support ${Number(review.score).toFixed(3)} · uncalibrated`));
      changes.append(row);
    }
    section.append(changes);
  }
  section.append(element("p", "hint", `${reviewed.length} of ${tags.length} observed tags have review scores. Unscored is unknown, not zero.`));
  const displayed = reviewed.slice(0, compact ? 3 : 24);
  const list = element("div", "vision-tag-list");
  for (const tag of displayed) {
    const row = element("article", "vision-tag");
    const confidence = tag.confidence;
    row.append(element("strong", "", tag.label || tag.id),
      element("span", "vision-score", `Support ${confidence.score.toFixed(3)}`),
      element("small", "", [confidence.source, confidence.model, confidence.calibrated ? "Calibrated" : "Not a calibrated probability"].filter(Boolean).join(" · ")));
    if (!compact) {
      row.append(element("code", "profile-path", (confidence.evidenceIds || []).join(", ")));
      const observation = tag.observations?.findLast(item => item.source === "local-model-review");
      if (observation?.reason) row.append(element("p", "hint", observation.reason));
    }
    list.append(row);
  }
  section.append(list);
  if (!compact) {
    const nativeDescription = vision.description?.status === "completed" && vision.description?.text;
    const description = nativeDescription || vision.review?.description;
    if (description) section.append(
      element("h4", "", "Image description · " + (nativeDescription ? vision.description.provider : vision.review?.model || "local-model-review")),
      element("p", "hint", description));
    for (const provider of vision.providers || []) {
      const row = element("p", "provider-state", `${provider.id}: ${provider.status}${provider.hresult ? " · " + provider.hresult : ""}`);
      row.dataset.state = provider.status;
      section.append(row, element("p", "hint", provider.message || ""));
    }
    const details = element("details");
    details.append(element("summary", "", "Full confidence, evidence and reflection metadata"),
      element("pre", "code", JSON.stringify(vision, null, 2)));
    section.append(details);
  } else if (reviewed.length > displayed.length) {
    section.append(element("small", "hint", `${reviewed.length - displayed.length} more scored tags in image Insights.`));
  }
  return section;
}

function visionStatusView() {
  const details = element("details", "vision-provider-details");
  details.append(element("summary", "", "Windows AI and local provider status"));
  if (imageVisionStatus) {
    for (const provider of imageVisionStatus.providers || []) {
      details.append(element("p", "hint", `${provider.id}: ${provider.status} — ${provider.message || ""}`));
    }
    details.append(element("pre", "code", JSON.stringify(imageVisionStatus, null, 2)));
    details.open = true;
  } else details.append(element("p", "hint", "Check providers to read readiness without downloading models."));
  return details;
}

function renderPane() {
  const pane = $("tools");
  const item = source();
  const kind = sourceKind(item);
  const hasSource = !!item?.exists;
  const hasVideo = hasSource && kind === "video";
  const hasAudio = hasVideo && (item.media == null || !!item.media.audioCodec);
  const audioHint = kind === "image" ? "No audio track in a still image" : kind === "document" ? "No audio track in a document" :
    !hasSource ? "Open a recording to use its audio track." : !hasAudio ? "This recording has no audio track." : "Use the recording’s first audio track.";
  const playback = () => (cursors.get(state.selectedId) || 0).toFixed(2);
  const usePlayhead = (input, title = "Use playhead") => button(title, () => {
    input.value = playback();
    input.dispatchEvent(new Event("input"));
  }, { enabled: hasVideo });
  const section = title => element("h4", "section-title", title);
  const label = title => element("h3", "", title);
  const hint = text => element("p", "hint", text);
  const current = outputs().find(output => output.id === selectedOutput);
  const actions = [];
  if (flipped) {
    pane.replaceChildren(label("Paperboy card"), hint("Export the selected source’s AgentCard manifest or bundle its source and outputs."),
      stack(act("Save card JSON", "exportCard", {}, { primary: true }),
        act("Copy card JSON", "copyCard"), act("Copy JSON Schema", "copySchema"),
        act("Build Paperboy bundle", "bundle", {}, { enabled: hasSource })));
    return;
  }

  switch (active) {
    case "video": {
      const limit = item?.media?.duration || 604800;
      const start = numberField("Start (s)", "start", "0", 0, limit);
      const end = numberField("End (s)", "end", String(Math.min(limit, 10)), 0, limit);
      const row = element("div", "input-row");
      row.append(start.wrapper, end.wrapper);
      actions.push(label(hasVideo ? "Clip tools" : "Video tools"));
      if (hasVideo) {
        const mark = element("div", "input-row");
        mark.append(usePlayhead(start.input, "Set start"), usePlayhead(end.input, "Set end"));
        for (const control of mark.children) control.title = "Use the current playhead";
        actions.push(row, mark, stack(act("Export clip", "clip", () => ({ start: start.value(), end: end.value() }), { primary: true }),
          act("Open source file", "openSource")));
        for (const clip of outputs("clip")) {
          actions.push(button("Preview " + clock(clip.start) + " clip", () => { clipPreview = clip.id; renderFront(item); }));
        }
      }
      const duration = numberField("Recording duration (s)", "duration", "10", 1, 600, "1");
      duration.input.id = "record-duration";
      actions.push(section("Record desktop"), duration.wrapper,
        stack(act("Start recording", "record", () => ({ duration: duration.value() }), { primary: !hasSource })));
      break;
    }
    case "screenshot": {
      const timestamp = numberField("Timestamp (s)", "timestamp", playback(), 0, item?.media?.duration || 604800);
      const threshold = numberField("Sensitivity threshold", "threshold", "0.04", 0.01, 0.95);
      const limit = numberField("Maximum frames", "limit", "100", 1, 300, "1");
      actions.push(label("Yumlog Tools"), stack(act("Capture desktop screenshot", "capture", {}, { primary: !hasSource }),
        act("Capture system specs", "systemSpecs")));
      const selectedImage = kind === "image" && hasSource;
      actions.push(section("Screenshot text and OCR"),
        hint(selectedImage ? `Selected screenshot: ${item.name}` : "Select a gallery photo, or select a captured image for analysis, to extract its text."),
        stack(act("Extract full text / OCR", "ocr", { force: true }, { primary: selectedImage, enabled: selectedImage }),
          act("Run full decimation", "decimate", {}, { enabled: selectedImage }),
          button("View image Insights", () => switchTab("insights"), { enabled: selectedImage })));
      const extractedText = selectedImage && outputs("imageText", "ocr").find(output => /\.txt$/i.test(output.name));
      if (extractedText) {
        const textPayload = { artifactId: extractedText.id };
        actions.push(stack(act("View extracted text", "readArtifact", textPayload),
          act("Open full text file", "openArtifact", textPayload),
          act("Save extracted text", "exportArtifact", textPayload)),
          hint("OCR reads the selected image locally. The saved text file contains the full extraction; recognition can miss or misread text."));
      }
      actions.push(section("Vision and confidence"),
        stack(act("Analyze image + confidence tags", "analyzeImage", {}, { enabled: selectedImage }),
          act("Check vision providers", "visionStatus"),
          act("Provision Windows AI models", "provisionVision", { feature: "all" })),
        hint("Provisioning may download Windows models. OS eligibility failures remain visible; local providers never impersonate native Windows AI."),
        visionStatusView());
      actions.push(section("Windows tools"), stack(
          act("Enable Remote Desktop", "windowsTask", { taskId: "remoteDesktop" }),
          act("Check for Updates", "windowsTask", { taskId: "windowsUpdate" }),
          act("Open Copilot Studio", "windowsTask", { taskId: "copilotStudio" })),
        hint("Remote Desktop opens Settings for your approval; Yumlog does not enable it. The update scan does not install updates automatically under Yumlog control."),
        hint("Copilot Studio opens https://copilotstudio.microsoft.com/ in your default browser. Sign-in remains yours."),
        button("Browse connected libraries", () => switchTab("library")));
      if (hasVideo) {
        actions.push(section("Video frame"), timestamp.wrapper, stack(usePlayhead(timestamp.input),
          act("Save frame", "frame", () => ({ timestamp: timestamp.value() }), { primary: true })),
        section("Scene changes"), threshold.wrapper, limit.wrapper, hint("Lower thresholds pick up smaller changes."),
        stack(act("Export scene frames", "scenes", () => ({ threshold: threshold.value(), limit: limit.value() }))));
      }
      if (current?.start != null) actions.push(button("Jump to " + clock(current.start), () => seek(current.start), { enabled: hasVideo }));
      break;
    }
    case "audio":
      actions.push(label("Audio tools"), hint(audioHint),
        stack(act("Extract WAV", "wave", {}, { primary: true, enabled: hasAudio }), act("Generate spectrogram", "spectrogram", {}, { enabled: hasAudio })));
      break;
    case "transcript": {
      if (kind === "image" || kind === "document") {
        actions.push(label("Source text"), hint(kind === "image" ? "Extract available image text with local OCR. No audio track in a still image." : "Extract local document fields without an audio transcript."),
          stack(act(kind === "image" ? "Read image text" : "Analyze document", kind === "image" ? "ocr" : "decimate", {}, { primary: true, enabled: hasSource }),
            act("Transcribe with Whisper", "transcribe", {}, { enabled: false })));
        break;
      }
      const configured = !!(state.settings.whisperPath && state.settings.whisperModel);
      actions.push(label("Transcript tools"),
        stack(act("Attach transcript", "attachTranscript", {}, { primary: true, enabled: !!item }),
          act("Extract embedded subtitles", "subtitles", {}, { enabled: hasVideo && (item.media == null || item.media.subtitleStreams > 0) }),
          act("Transcribe with Whisper", "transcribe", {}, { enabled: hasAudio && configured }),
          act("Transcribe with gen-audio VibeVoice", "genAudioTranscribe", {}, { enabled: hasAudio && !!state.settings.vibeVoiceModel })));
      if (!configured) actions.push(hint("Add a whisper.cpp executable and model in Settings."));
      if (!state.settings.vibeVoiceModel) actions.push(hint("Set a VibeVoice ASR checkpoint folder in Settings to transcribe with gen-audio."));
      break;
    }
    case "agents":
      actions.push(label("Local workers"), hint("Run the selected source’s local pipeline from here or Insights. Use Library to inspect evidence and schemas. Missing capabilities are reported, not substituted."),
        stack(act("Run full decimation", "decimate", {}, { primary: true, enabled: hasSource }), act("Load capability catalog", "catalog")),
        section("Windows AI OCR"), stack(act("Check OCR readiness", "ocrStatus"), act("Load OCR model", "loadOcr")));
      if (kind === "video") actions.push(section("Agent Voices"), button("Browse detected voices", () => $("agent-voices")?.scrollIntoView({ block: "start" })));
      actions.push(section("wingen.image"), stack(act("Check vision providers", "visionStatus"),
        act("Analyze image + confidence tags", "analyzeImage", {}, { enabled: kind === "image" && hasSource })), visionStatusView());
      break;
    case "voices": {
      const voice = field("Installed Windows voice", "voice", voices[0]?.name, { options: voices.map(item => item.name) });
      const script = field("Narration script", "script", "", { type: "textarea" });
      script.input.maxLength = 10000;
      const genAudioReady = !!state.settings.genAudioVoice;
      actions.push(label("Script narration"), stack(act("List installed voices", "voices")));
      if (voices.length) actions.push(voice.wrapper);
      actions.push(script.wrapper);
      const renders = [];
      if (voices.length) renders.push(act("Render WAV narration", "speak",
        () => ({ voice: voice.value(), script: script.value() }), { primary: true, enabled: !!video() }));
      renders.push(act("Render with gen-audio", "genAudioSpeak", () => ({ script: script.value() }),
        { primary: !voices.length, enabled: !!video() && genAudioReady }));
      actions.push(stack(...renders));
      if (!genAudioReady) actions.push(hint("Set a gen-audio voice in Settings to narrate with gen-audio engines such as Kokoro."));
      if (!item) actions.push(hint("Open a recording to save narration to its card."));
      if (kind && kind !== "video") actions.push(hint(audioHint));
      break;
    }
    case "insights": {
      const frames = outputs("frame", "screenshot");
      if (kind === "image") actions.push(section("wingen.image"), stack(
        act("Analyze image + confidence tags", "analyzeImage", {}, { enabled: hasSource }),
        act("Check vision providers", "visionStatus")), visionStatusView());
      const frame = field("Frame for OCR", "ocrFrame", frames[0]?.name, { options: frames.map((image, index) => (index + 1) + ". " + image.name) });
      actions.push(label("Semantic layers"), hint(kind === "image"
        ? "Analyze the selected original image: dimensions, hash, measured colors, available OCR and evidence-linked cards. No voice or audio attributes are invented."
        : kind === "document" ? "Distill local document fields into source-linked cards. Unsupported or unavailable fields stay unknown."
        : "Process the full original recording. Existing attached captions are reused; otherwise configure local Whisper in Settings. Inferred fields are labeled and unsupported attributes stay unknown."),
        stack(act("Run full decimation", "decimate", {}, { primary: true, enabled: hasSource }),
          act("Import verified analysis", "importAnalysis", {}, { enabled: hasVideo }),
          button("Browse atomic Library", () => switchTab("library"))),
        section("Analysis tools"), stack(act(kind === "image" ? "Refresh image metadata" : "Refresh media metadata", "probe", {}, { enabled: hasSource }),
        act("Open source file", "openSource", {}, { enabled: hasSource })));
      if (kind === "image") actions.push(act("Read image text", "ocr", {}, { enabled: hasSource }));
      if (kind === "video") {
        actions.push(act("Export MDKG runbook", "runbook", {}, { enabled: !!state.hasTimedMetadata }));
        if (!state.hasTimedMetadata) actions.push(hint("Runbook export needs a matching .mdkg sidecar."));
      }
      if (frames.length && kind !== "image") actions.push(section("Frame OCR"), frame.wrapper, stack(act("Analyze selected frame", "ocr",
        () => ({ artifactId: frames[frame.input.selectedIndex].id }))));
      if (current && ["ocr", "imageText", "runbook", "semanticReport", "bitdot", "atomicLibrary", "systemSpecs"].includes(current.kind)) actions.push(act("View analysis", "readArtifact", { artifactId: current.id }));
      break;
    }
    case "bitcube": {
      const cube = outputs("bitcube")[0];
      actions.push(label(kind === "image" ? "Visual bitcube" : "Inverse-HDR bitcube"),
        hint(kind === "image" ? "Native measured RGB, x/y and luminance cube for the selected image. This is not the gen-audio library_r3 audio cube."
          : kind === "document" ? "Documents do not have an image plane or audio track. Inspect extracted fields in Library."
          : "Port of the gen-audio library_r3 cube: signal, tonality, confidence and quality layers, plus cube uid, revision and covered range."),
        stack(act("Build / refresh bitcube", "bitcube", {}, { primary: true, enabled: hasSource && (kind === "image" || hasAudio) }),
          act("Extract WAV", "wave", {}, { enabled: hasAudio })));
      if (kind === "image") actions.push(hint("No audio track in a still image"));
      if (cube) actions.push(section("Cube files"), stack(act("Open cube JSON", "openArtifact", { artifactId: cube.id }), act("Save cube JSON", "exportArtifact", { artifactId: cube.id })));
      const png = outputs("bitcubePng")[0];
      if (png) actions.push(act("Open cube preview", "openArtifact", { artifactId: png.id }));
      break;
    }
    case "library": {
      const libraryOutput = outputs("atomicLibrary")[0];
      actions.push(label("Atomic schema library"), hint("Image, video, audio and document cards retain source evidence. Flip a card to inspect its JSON, provenance and unknown attributes."),
        hint(item ? "Selected source: " + item.name : "Choose an asset for source analysis, or choose a connected library to analyze a bounded batch."),
        stack(act("Load / refresh library", "library", {}, { primary: true, enabled: !!libraryOutput }),
          act("Run full decimation", "decimate", {}, { enabled: hasSource }),
          act("Attach source document", "attachDocument", {}, { enabled: !!video() })));
      actions.push(button("View selected source cards", () => {
        $("atomic-cards-heading")?.scrollIntoView({ block: "start" });
        $("atomic-cards-heading")?.focus({ preventScroll: true });
      }, { enabled: !!libraryOutput }));
      if (libraryOutput) actions.push(section("Export"), stack(act("Save library JSON", "exportArtifact", { artifactId: libraryOutput.id }), act("Open library file", "openArtifact", { artifactId: libraryOutput.id })));
      const schemaOutput = outputs("schema")[0];
      if (schemaOutput) actions.push(act("Save atomic JSON Schema", "exportArtifact", { artifactId: schemaOutput.id }));
      actions.push(section("Attribute meaning"), hint("Measured: extracted directly. Inferred: a labeled estimate. Unknown: not measured. A field in the schema does not imply that a voice, emotion, avatar, font or identity was detected."));
      break;
    }
    case "harvest":
      actions.push(label("Paperboy delivery"),
        stack(act("Harvest configured folder", "harvestWorkspace",
          { workspaceDirectory: state.settings.screenshotDirectory }, { primary: true }),
          act("Build Paperboy bundle", "bundle", {}, { enabled: hasSource }),
          act("Save card JSON", "exportCard", {}, { enabled: !!item }),
          act("Open source file", "openSource", {}, { enabled: hasSource }),
          act("Open output folder", "openOutput")));
      break;
    case "settings": {
      actions.push(label("Configuration"),
        facts([["Storage", "Local"], ["Image mode", state.settings.imageAnalysisMode || "ocr"],
          ["FFmpeg", state.settings.ffmpegPath ? "Custom" : "Configured/PATH"],
          ["Whisper", state.settings.whisperModel && state.settings.whisperPath ? "Configured" : "Optional"]]),
        section("Local-only boundaries"),
        hint("The screenshot gallery reads its configured folder without moving or uploading images."),
        hint("Blank optional tool paths use Yumlog configuration and environment variables. Vision endpoints must remain loopback-only."),
        hint("Settings are saved per workspace profile; source files are never moved by configuration changes."));
      break;
    }
  }
  if (current) {
    const payload = { artifactId: current.id };
    actions.push(section("Selected output"), hint(current.name), stack(act("Open file", "openArtifact", payload), act("Save a copy", "exportArtifact", payload)));
    if (["frame", "screenshot"].includes(current.kind)) actions.push(act("Select image for analysis", "selectImageArtifact", payload, { primary: true }));
  }
  pane.replaceChildren(...actions);
}

function renderCard() {
  const current = source();
  const tab = state.tabs.find(tab => tab.key === active);
  $("card").dataset.size = state.settings.cardSize;
  $("card").dataset.tab = active;
  $("card-size").value = state.settings.cardSize;
  $("card-title").textContent = tab?.label || "Video";
  $("flip").disabled = !state.paperboy;
  renderTabs();
  renderFront(current);
  renderBack();
  setFlip(flipped);
}

function render() {
  const item = source();
  const selectedProject = (state.projects || []).find(project => project.id === state.selectedProjectId);
  $("workspace-title").textContent = active === "screenshot" ? "Screenshots" : item?.title || item?.name || selectedProject?.name || "Capture workspace";
  $("workspace-title").title = $("workspace-title").textContent;
  $("workspace-meta").textContent = active === "screenshot" ? state.screenshotGallery?.directory || "Current-user screenshot library" : item?.media
    ? [item.name, clock(item.media.duration), item.media.width + " × " + item.media.height].join("  ·  ")
    : item ? [item.name, sourceKind(item), item.width && item.height ? `${item.width} × ${item.height}` : "", item.path || ""].filter(Boolean).join("  ·  ")
      : selectedProject ? selectedProject.path : "Screenshots, recordings and connected libraries";
  $("workspace-meta").title = $("workspace-meta").textContent;
  renderLibrary();
  renderCard();
  renderProfile();
  renderWorkspaceLayers();
}

function renderProfile() {
  const profile = state.profile;
  const connections = profile?.connections || [];
  const name = profile?.displayName || profile?.userName || "User profile";
  $("profile-user").textContent = name;
  $("profile-avatar").textContent = Array.from(name)[0]?.toUpperCase() || "Y";
  const enabled = connections.filter(connection => connection.enabled).length;
  $("profile-status").textContent = enabled ? `${enabled} local adapter${enabled === 1 ? "" : "s"} enabled` : "Connections and folders";
  $("profile-identity").textContent = profile ? `${profile.userName} - ${profile.userProfile}` : "Waiting for the native user profile.";
  if (!$("profile-dialog").open) return;
  const focusId = document.activeElement?.id;
  const statuses = { "not-checked": "Not checked", available: "Available", connected: "Connected", unavailable: "Unavailable", error: "Connection error" };
  const rows = connections.map(connection => {
    const row = element("article", "profile-connection");
    row.setAttribute("aria-label", connection.name);
    const header = element("div", "profile-connection-header");
    const badge = element("span", "profile-badge", statuses[connection.status] || "Not checked");
    badge.dataset.status = connection.status;
    header.append(element("h4", "", connection.name), badge);
    row.append(header, element("p", "hint", connection.detail));
    if (connection.executable) row.append(element("code", "profile-path", connection.executable));
    const distributions = profile.wslDistributions || [];
    if (connection.id === "wsl" && distributions.length) {
      const wrapper = element("label", "field", "WSL distribution");
      const select = element("select");
      select.id = "profile-wsl-distribution";
      select.disabled = pending;
      const selected = profileWslDraft || profile.selectedWslDistribution;
      for (const distribution of distributions) {
        const option = element("option", "", distribution);
        option.value = distribution;
        select.append(option);
      }
      if (distributions.includes(selected)) select.value = selected;
      profileWslDraft = select.value;
      select.addEventListener("change", () => { profileWslDraft = select.value; });
      wrapper.append(select);
      row.append(wrapper);
    }
    const payload = () => ({ connectionId: connection.id, wslDistribution: profileWslDraft || profile.selectedWslDistribution || "" });
    const canOpen = !!connection.executable && (connection.id !== "wsl" || distributions.length > 0);
    const connect = act(connection.enabled ? "Reconnect" : "Connect", "connectProfile", payload, { primary: true, enabled: canOpen });
    connect.id = "profile-connect-" + connection.id;
    connect.setAttribute("aria-label", `${connection.enabled ? "Reconnect" : "Connect"} ${connection.name}`);
    const open = act("Open " + connection.name, "openProfileConnection", payload, { enabled: canOpen });
    open.id = "profile-open-" + connection.id;
    const actions = element("div", "profile-actions");
    actions.append(connect, open);
    if (connection.enabled) {
      const disconnect = act("Disconnect", "disconnectProfile", { connectionId: connection.id });
      disconnect.id = "profile-disconnect-" + connection.id;
      disconnect.setAttribute("aria-label", "Disconnect " + connection.name);
      disconnect.title = "Disable this Studio adapter; leave the tool and its account signed in.";
      actions.append(disconnect);
    }
    row.append(actions);
    return row;
  });
  $("profile-connections").replaceChildren(...(rows.length ? rows : [element("p", "hint", "Local tool discovery is not available yet.")]));
  $("profile-folder-mode").textContent = profile?.oneDriveRoot
    ? `OneDrive-aware storage: ${profile.oneDriveRoot}. ${profile.folderMode || ""}`
    : "Local Windows folders. Configure OneDrive to use cloud-backed user folders.";
  const folders = (profile?.folders || []).map(folder => {
    const row = element("div", "profile-folder");
    const text = element("div");
    text.append(element("h4", "", folder.label), element("code", "profile-path", folder.path));
    const open = act("Open", "openProfileFolder", { folderKey: folder.key });
    open.setAttribute("aria-label", "Open " + folder.label + " folder");
    row.append(text, open);
    return row;
  });
  $("profile-folders").replaceChildren(...folders);
  if (focusId && $(focusId)) $(focusId).focus({ preventScroll: true });
}

$("profile-button").addEventListener("click", () => {
  $("profile-dialog").showModal();
  renderProfile();
  $("profile-close").focus();
});
$("profile-close").addEventListener("click", () => $("profile-dialog").close());
$("profile-dialog").addEventListener("close", () => $("profile-button").focus());
$("profile-refresh").addEventListener("click", () => run("refreshProfile"));
$("library-toggle").addEventListener("click", () => setLibrary(document.body.dataset.libraryOpen !== "true"));
$("search").addEventListener("input", renderLibrary);
$("import").addEventListener("click", () => run("import"));
$("record").addEventListener("click", () => {
  setFlip(false);
  switchTab("video");
  $("record-duration")?.focus();
});
$("card-size").addEventListener("change", event => run("setSize", { cardSize: event.target.value }));
$("output-folder").addEventListener("click", () => run("openOutput"));
$("workspace-card")?.addEventListener("click", () => { setFlip(false); switchTab("settings"); });
$("refresh-context")?.addEventListener("click", () => run("refreshContext"));
$("connected-libraries").addEventListener("click", () => { setFlip(false); switchTab("library"); });
$("new-project")?.addEventListener("click", () => {
  const dialog = $("project-dialog");
  const input = $("project-name");
  if (input) input.value = "";
  if (dialog?.showModal) dialog.showModal();
  input?.focus();
});
$("project-form")?.addEventListener("submit", event => {
  const submitter = event.submitter;
  if (submitter && submitter.value === "create") {
    const name = $("project-name")?.value.trim();
    if (name) void run("newProject", { name });
  }
});
$("flip").addEventListener("click", () => setFlip(!flipped));
$("layer-switcher").addEventListener("click", event => {
  const control = event.target.closest("[data-layer]");
  if (control) setWorkspaceLayer(control.dataset.layer);
});
render();
run("snapshot");
