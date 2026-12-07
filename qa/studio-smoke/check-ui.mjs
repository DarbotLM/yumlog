import { strict as assert } from "node:assert";

const screenshotPath = process.argv.slice(2).find(value => !value.startsWith("--")) || "studio-ui.png";
const { chromium } = await import(process.env.YUMLOG_PLAYWRIGHT_MODULE || "playwright-core");
const browser = await chromium.connectOverCDP(process.env.YUMLOG_STUDIO_CDP || "http://127.0.0.1:47619");
// The DevTools endpoint can list the Studio target a moment before Playwright attaches it, so poll every context briefly.
let page;
for (let attempt = 0; attempt < 60 && !page; attempt++) {
  page = browser.contexts().flatMap(item => item.pages()).find(item => item.url().includes("yumlog-studio.local"));
  if (!page) await new Promise(resolve => setTimeout(resolve, 250));
}
assert.ok(page, "Could not find the native studio WebView");
page.setDefaultTimeout(8000);
const errors = [];
page.on("pageerror", error => errors.push(error.message));
page.on("requestfailed", item => {
  const detail = item.failure()?.errorText;
  if (detail !== "net::ERR_ABORTED") console.log(item.url(), detail);
});
async function checkProfile() {
  await page.waitForFunction(() => typeof state !== "undefined" && state.profile && !pending, undefined, { timeout: 30000, polling: 100 });
  const profile = await page.evaluate(() => state.profile);
  assert.equal(profile.userName.toLowerCase(), process.env.USERNAME.toLowerCase());
  assert.ok(profile.userProfile);
  assert.deepEqual(profile.connections.map(item => item.id).sort(), ["copilot", "workiq", "wsl"]);
  assert.deepEqual(profile.folders.map(item => item.key).sort(), ["documents", "pictures", "screenshots", "videos"]);
  for (const folder of profile.folders) assert.ok(folder.path && !folder.path.includes("%USERPROFILE%"));
  const currentTab = await page.locator('[role="tab"][aria-selected="true"]').getAttribute("id");
  if (await page.locator("#profile-dialog").evaluate(node => node.open)) await page.locator("#profile-close").click();
  await page.locator("#profile-button").click();
  await page.getByRole("dialog", { name: "Profile and connections" }).waitFor();
  assert.equal(await page.locator(".profile-connection").count(), 3);
  assert.equal(await page.locator(".profile-folder").count(), 4);
  assert.equal(await page.locator("#profile-close").evaluate(node => node === document.activeElement), true);
  await page.locator("#profile-refresh").click();
  await page.waitForFunction(() => document.querySelector("#profile-dialog").getAttribute("aria-busy") === "false", undefined, { timeout: 90000, polling: 100 });
  assert.equal(await page.locator("#profile-message").getAttribute("data-error"), "false");
  if (process.argv.includes("--connect-local")) {
    const refreshed = await page.evaluate(() => state.profile);
    assert.equal(refreshed.folderMode, "isolated", "Connection exercises must not alter production preferences");
    for (const connection of refreshed.connections.filter(item => item.id !== "wsl" && item.status === "available" && !item.enabled)) {
      await page.locator("#profile-connect-" + connection.id).click();
      await page.waitForFunction(id => !pending && state.profile.connections.find(item => item.id === id)?.status === "connected", connection.id);
      await page.locator("#profile-disconnect-" + connection.id).click();
      await page.waitForFunction(id => !pending && !state.profile.connections.find(item => item.id === id)?.enabled, connection.id);
    }
    if (refreshed.wslDistributions.length) {
      await page.evaluate(() => run("connectProfile", { connectionId: "wsl", wslDistribution: "__yumlog_missing_distribution__" }));
      assert.equal(await page.locator('#profile-connections article[aria-label="WSL"] .profile-badge').getAttribute("data-status"), "error");
      assert.equal(await page.locator("#profile-message").getAttribute("data-error"), "true");
    }
    await page.locator("#profile-refresh").click();
    await page.waitForFunction(() => !pending, { timeout: 90000 });
    assert.equal(await page.locator("#profile-message").getAttribute("data-error"), "false");
    console.log("Local CLI adapter connect/disconnect and visible WSL rejection passed without authentication or prompts");
  }
  await page.screenshot({ path: screenshotPath.replace(/\.png$/, "-profile.png"), fullPage: true, animations: "disabled" });
  await page.keyboard.press("Escape");
  assert.equal(await page.locator("#profile-button").evaluate(node => node === document.activeElement), true);
  assert.equal(await page.locator('[role="tab"][aria-selected="true"]').getAttribute("id"), currentTab);
  console.log("Current-user profile, local tool discovery, folder controls and dialog keyboard focus passed");
}

async function checkImageZoom(preview) {
  const viewport = preview.locator(".image-viewport");
  await preview.getByRole("button", { name: "100% — natural image pixels", exact: true }).waitFor();
  await page.waitForFunction(() => [...document.querySelectorAll(".image-preview img")]
    .every(image => image.complete && image.naturalWidth > 0));
  const geometry = () => preview.evaluate(node => {
    const image = node.querySelector("img"), viewport = node.querySelector(".image-viewport");
    const box = image.getBoundingClientRect();
    return {
      scale: Number(node.dataset.zoom), fit: node.dataset.fit, width: box.width, height: box.height,
      naturalWidth: image.naturalWidth, naturalHeight: image.naturalHeight,
      viewportWidth: viewport.clientWidth, viewportHeight: viewport.clientHeight,
      scrollTop: viewport.scrollTop, scrollLeft: viewport.scrollLeft,
      scrollHeight: viewport.scrollHeight, transform: getComputedStyle(image).transform
    };
  });
  const fitted = await geometry();
  assert.equal(fitted.fit, "true", "Every newly opened preview starts fitted");
  assert.ok(fitted.width <= fitted.viewportWidth + 1 && fitted.height <= fitted.viewportHeight + 1);
  assert.ok(fitted.scale > 0 && fitted.scale <= 1);
  await preview.getByRole("button", { name: "100% — natural image pixels", exact: true }).click();
  const actual = await geometry();
  assert.equal(actual.scale, 1);
  assert.equal(actual.transform, "none", "Zoom must size the real image, not transform it");
  assert.ok(Math.abs(actual.width - actual.naturalWidth) < 1 && Math.abs(actual.height - actual.naturalHeight) < 1);
  assert.equal(actual.scrollTop, 0, "100% starts at the top for reading long screenshots");
  assert.equal(actual.scrollLeft, 0);
  await preview.getByRole("button", { name: "Zoom in", exact: true }).focus();
  await page.keyboard.press("Enter");
  assert.equal((await geometry()).scale, 1.25, "Toolbar controls must work from the keyboard");
  await preview.getByRole("button", { name: "Zoom out", exact: true }).click();
  assert.equal((await geometry()).scale, 1);
  await viewport.focus();
  await page.keyboard.press("+");
  assert.equal((await geometry()).scale, 1.25);
  await page.keyboard.press("0");
  assert.equal((await geometry()).fit, "true");
  await page.keyboard.press("1");
  assert.equal((await geometry()).scale, 1);
  if (actual.naturalHeight > actual.viewportHeight + 160) {
    await viewport.evaluate(node => { node.scrollTop = 100; });
    await page.keyboard.press("ArrowDown");
    assert.equal((await geometry()).scrollTop, 140);
    const anchored = await viewport.evaluate(node => {
      const image = node.querySelector("img"), root = node.closest(".image-preview");
      const box = node.getBoundingClientRect(), y = box.top + node.clientTop + node.clientHeight / 2;
      const before = (y - image.getBoundingClientRect().top) / Number(root.dataset.zoom);
      const ordinary = new WheelEvent("wheel", { deltaY: -100, cancelable: true, bubbles: true });
      const ordinaryAllowed = node.dispatchEvent(ordinary), unchanged = Number(root.dataset.zoom) === 1;
      const wheel = new WheelEvent("wheel", {
        deltaY: -100, ctrlKey: true, cancelable: true, bubbles: true,
        clientX: box.left + box.width / 2, clientY: y
      });
      node.dispatchEvent(wheel);
      return {
        before, after: (y - image.getBoundingClientRect().top) / Number(root.dataset.zoom),
        zoom: Number(root.dataset.zoom), prevented: wheel.defaultPrevented, ordinaryAllowed, unchanged
      };
    });
    assert.ok(anchored.ordinaryAllowed && anchored.unchanged, "Ordinary wheel input stays native scrolling");
    assert.ok(anchored.prevented && anchored.zoom > 1, "Ctrl+wheel zooms only this image");
    assert.ok(Math.abs(anchored.before - anchored.after) < 2, "The image pixel under the wheel cursor stays anchored");
    await viewport.press("End");
    const bottom = await geometry();
    assert.ok(Math.abs(bottom.scrollTop + bottom.viewportHeight - bottom.scrollHeight) <= 1, "Tall image bottom remains reachable");
  }
  await viewport.evaluate(node => {
    for (let count = 0; count < 80; count++) node.dispatchEvent(new KeyboardEvent("keydown", { key: "+", bubbles: true }));
  });
  assert.equal((await geometry()).scale, 8, "Maximum image zoom is bounded at 800%");
  assert.equal(await preview.getByRole("button", { name: "Zoom in", exact: true }).isEnabled(), false);
  assert.match(await preview.locator(".image-zoom-level").textContent(), /^800%/);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), true);
  await viewport.evaluate(node => {
    for (let count = 0; count < 80; count++) node.dispatchEvent(new KeyboardEvent("keydown", { key: "-", bubbles: true }));
  });
  assert.ok(Math.abs((await geometry()).scale - Math.min(.1, fitted.scale)) < .000001);
  assert.equal(await preview.getByRole("button", { name: "Zoom out", exact: true }).isEnabled(), false);
  await preview.getByRole("button", { name: "Fit image", exact: true }).click();
  assert.equal((await geometry()).fit, "true");
  console.log(`Image zoom passed: ${actual.naturalWidth} × ${actual.naturalHeight}, fit, natural pixels, keyboard, 800% bound and scroll isolation`);
}

async function checkLibraries(analyzeImage) {
  const go = label => page.getByRole("tab", { name: label, exact: true }).click();
  const ready = () => page.waitForFunction(() => !pending, undefined, { timeout: 180000 });
  await go("Screenshot");
  await page.getByRole("heading", { name: "Yumlog Tools", exact: true }).waitFor();
  assert.equal(await page.getByRole("heading", { name: "Screenshot tools", exact: true }).count(), 0);
  for (const label of ["Enable Remote Desktop", "Check for Updates", "Open Copilot Studio", "Capture desktop screenshot", "Capture system specs"]) {
    assert.equal(await page.getByRole("button", { name: label, exact: true }).isEnabled(), true);
  }
  await page.getByText(/Remote Desktop opens Settings for your approval/).waitFor();
  await page.getByText(/default browser\. Sign-in remains yours/).waitFor();
  // Inspect the Windows launch controls without opening Settings, browsers or external services.
  await go("Library");
  await ready();
  await page.getByRole("region", { name: "Connected libraries", exact: true }).waitFor();
  await page.getByRole("button", { name: "Scan connected libraries", exact: true }).click();
  await ready();
  assert.equal(await page.locator("#status").getAttribute("data-error"), "false");
  const snapshot = await page.evaluate(() => ({
    libraries: state.connectedLibraries, assets: state.libraryAssets,
    profileMode: state.profile.folderMode, source: state.selectedSource
  }));
  assert.ok(Array.isArray(snapshot.libraries) && snapshot.libraries.length > 0);
  assert.ok(Array.isArray(snapshot.assets));
  assert.ok(snapshot.libraries.some(library => /screenshot/i.test(library.name)));
  assert.ok(snapshot.libraries.some(library => /video/i.test(library.name)));
  assert.equal(await page.getByLabel("Connected library", { exact: true }).locator("option").count(), snapshot.libraries.length + 1);
  await page.getByRole("searchbox", { name: "Find a library asset", exact: true }).fill("__yumlog_no_matching_asset__");
  assert.equal(await page.locator(".library-asset").count(), 0);
  await page.getByRole("searchbox", { name: "Find a library asset", exact: true }).fill("");
  await page.getByRole("heading", { name: "Selected source · atomic cards", exact: true }).waitFor();

  if (analyzeImage) {
    assert.equal(snapshot.profileMode, "isolated", "Image analysis smoke must use the isolated native backend, never production sources");
    const target = snapshot.assets.find(asset => asset.kind === "image" && asset.exists &&
      (!process.env.YUMLOG_STUDIO_IMAGE_NAME || asset.name === process.env.YUMLOG_STUDIO_IMAGE_NAME));
    assert.ok(target, "An actual image fixture must be indexed by the native backend");
    await page.getByLabel("Connected library", { exact: true }).selectOption(target.libraryId);
    await page.getByRole("searchbox", { name: "Find a library asset", exact: true }).fill(target.name);
    await page.locator(".library-asset").filter({ has: page.getByText(target.name, { exact: true }) }).first().click();
    await ready();
    assert.equal(await page.evaluate(() => state.selectedSource.kind), "image");
    assert.equal(await page.evaluate(() => state.selectedSource.path), target.path);
    assert.equal(await page.locator("#tab-library").getAttribute("aria-selected"), "true");
    assert.equal(await page.getByRole("button", { name: "Run full decimation", exact: true }).isEnabled(), true);
    await go("Insights");
    await page.getByText("Dimensions", { exact: true }).waitFor();
    await checkImageZoom(page.locator("#tool-face .image-preview"));
    assert.ok((await page.locator("#workspace-title").textContent()).length > 0);
    await page.getByRole("button", { name: "Run full decimation", exact: true }).click();
    await ready();
    assert.equal(await page.locator("#status").getAttribute("data-error"), "false");
    const analyzed = await page.evaluate(() => ({ source: state.selectedSource, artifacts: state.artifacts }));
    assert.ok(analyzed.source.width > 0 && analyzed.source.height > 0 && analyzed.source.bytes > 0);
    assert.match(analyzed.source.sha256, /^[a-f0-9]{64}$/i);
    assert.ok(analyzed.artifacts.some(item => item.kind === "atomicLibrary" && item.exists));
    assert.ok(analyzed.artifacts.some(item => item.kind === "semanticReport" && item.exists));
    await go("Screenshot");
    await page.getByRole("heading", { name: "Yumlog Tools", exact: true }).waitFor();
    await page.getByRole("button", { name: "Extract full text / OCR", exact: true }).click();
    await ready();
    assert.equal(await page.locator("#status").getAttribute("data-error"), "false");
    await page.getByRole("button", { name: "View extracted text", exact: true }).waitFor();
    assert.equal(await page.getByRole("button", { name: "Save extracted text", exact: true }).isEnabled(), true);
    await page.getByRole("region", { name: "Extracted screenshot text", exact: true }).waitFor();
    await page.screenshot({ path: screenshotPath.replace(/\.png$/, "-screenshot-tools.png"), fullPage: true, animations: "disabled" });
    await go("Library");
    await ready();
    await page.getByLabel("Filter card modality").selectOption("image");
    assert.ok(await page.locator(".atomic-card").count() > 0);
    assert.ok((await page.locator(".atomic-card .atomic-modality").allTextContents()).every(value => value === "image"));
    await go("bitcube");
    await ready();
    assert.ok(await page.evaluate(() => currentBitcube()), "Saved visual cubes must load without truncating their point arrays");
    await page.getByRole("button", { name: "Build / refresh bitcube", exact: true }).click();
    await ready();
    const cube = await page.evaluate(() => currentBitcube());
    assert.ok(cube);
    const visual = cube.cube || cube;
    assert.ok(["image", "visual"].includes(cube.modality || visual.modality));
    assert.equal(cube.sourceSha256 || visual.source_sha256 || visual.sourceSha256, analyzed.source.sha256);
    assert.ok((cube.pointsPreview || visual.points_preview || visual.pointsPreview).length > 0);
    await page.getByRole("region", { name: "Measured image bitcube", exact: true }).waitFor();
    assert.ok(await page.locator(".visual-bitcube canvas").count() > 0);
    assert.ok(await page.locator(".visual-bitcube canvas").evaluate(canvas => {
      const pixels = canvas.getContext("2d").getImageData(0, 0, canvas.width, canvas.height).data;
      for (let i = 0; i < pixels.length; i += 4) {
        if (pixels[i] !== 11 || pixels[i + 1] !== 13 || pixels[i + 2] !== 17) return true;
      }
      return false;
    }), "Visual cube must paint measured points, not only an empty canvas");
    await page.screenshot({ path: screenshotPath.replace(/\.png$/, "-bitcube.png"), fullPage: true, animations: "disabled" });
    assert.ok(!(await page.locator(".visual-bitcube .bitcube-layer h3").allTextContents()).some(value => ["signal", "tonality", "confidence", "quality"].includes(value)));
    assert.equal(await page.getByRole("button", { name: "Extract WAV", exact: true }).isEnabled(), false);
    await go("Audio");
    assert.equal(await page.getByRole("button", { name: "Extract WAV", exact: true }).isEnabled(), false);
    await page.getByText("No audio track in a still image", { exact: true }).first().waitFor();
    await go("Transcript");
    assert.equal(await page.getByRole("button", { name: "Transcribe with Whisper", exact: true }).isEnabled(), false);
    await go("Agents");
    await page.getByText("Image inspector", { exact: true }).waitFor();
    assert.equal(await page.locator("#agent-voices").count(), 0);
    await go("Voices");
    const imageDraft = "Isolated image source draft — do not synthesize";
    await page.getByLabel("Narration script").fill(imageDraft);
    assert.equal(await page.getByRole("button", { name: "Render with gen-audio", exact: true }).isEnabled(), false);
    await go("Harvest");
    assert.equal(await page.getByRole("button", { name: "Build Paperboy bundle", exact: true }).isEnabled(), true);
    const card = await page.evaluate(() => state.paperboy);
    assert.ok(card && JSON.stringify(card).includes(target.name));
    const other = snapshot.assets.find(asset => asset.kind === "image" && asset.exists && asset.id !== target.id);
    if (other) {
      await page.evaluate(assetId => run("selectLibraryAsset", { assetId }), other.id);
      assert.equal(await page.evaluate(() => state.selectedSource.path), other.path);
      assert.equal(await page.evaluate(() => bitcubeAsset), null);
      assert.equal(await page.evaluate(() => atomicLibrary), null);
      assert.equal(await page.evaluate(() => previews.size), 0);
      await page.evaluate(assetId => run("selectLibraryAsset", { assetId }), target.id);
      await go("Voices");
      assert.equal(await page.getByLabel("Narration script").inputValue(), imageDraft);
    }
    console.log("Real image selection, analysis, atomic cards, measured visual cube, modality gating and cache invalidation passed");
  }
  await page.screenshot({ path: screenshotPath, fullPage: true, animations: "disabled" });
  await page.setViewportSize({ width: 480, height: 760 });
  await go("Library");
  await ready();
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), true);
  await page.screenshot({ path: screenshotPath.replace(/\.png$/, "-libraries-mobile.png"), fullPage: true, animations: "disabled" });
  assert.deepEqual(errors, []);
  console.log("Connected library picker, scan, search, responsive layout and Windows launch controls passed (no Windows tasks launched)");
}

if (process.argv.includes("--landing-only")) await page.reload();
await checkProfile();
if (process.argv.includes("--zoom-only")) {
  await page.getByRole("tab", { name: "Screenshot", exact: true }).click();
  await page.getByRole("heading", { name: "Screenshot flipcards", exact: true }).waitFor();
  if (process.env.YUMLOG_STUDIO_IMAGE_NAME) {
    await page.getByRole("searchbox", { name: "Find a photo", exact: true }).fill(process.env.YUMLOG_STUDIO_IMAGE_NAME);
  }
  const trigger = page.locator(".photo-card [data-preview-photo]").first();
  const photoId = await trigger.getAttribute("data-preview-photo");
  await trigger.click();
  await checkImageZoom(page.locator(".photo-preview .image-preview"));
  await page.screenshot({ path: screenshotPath, fullPage: true, animations: "disabled" });
  await page.getByRole("button", { name: "Close photo preview", exact: true }).click();
  assert.equal(await page.evaluate(id => document.activeElement?.dataset.previewPhoto === id, photoId), true);
  assert.equal(await page.locator(".photo-preview img").count(), 0);
  assert.deepEqual(errors, []);
} else if (process.argv.includes("--landing-only")) {
  await page.getByRole("tab", { name: "Screenshot", exact: true }).click();
  await page.getByRole("heading", { name: "Screenshot flipcards", exact: true }).waitFor();
  await page.waitForFunction(() => [...document.querySelectorAll(".photo-tile img")].slice(0, 4).every(img => img.complete && img.naturalWidth > 0));
  assert.ok(await page.locator(".photo-card").count() > 0);
  assert.equal(await page.locator(".photo-preview img").count(), 0, "Landing must show tiles, not a forced large preview");
  assert.equal(await page.locator(".photo-options").getAttribute("open"), null);
  await page.locator(".photo-card").first().getByRole("button", { name: "Flip", exact: true }).click();
  assert.equal(await page.locator(".photo-card").first().getAttribute("data-flipped"), "true");
  await page.locator(".photo-card").first().getByRole("button", { name: "Image", exact: true }).click();
  if (process.env.YUMLOG_LANDING_QUERY) {
    const query = process.env.YUMLOG_LANDING_QUERY;
    await page.getByRole("searchbox", { name: "Find a photo", exact: true }).fill(query);
    await page.waitForFunction(value => photoSearchQuery === value && Array.isArray(photoSearchResults), query, { timeout: 60000 });
    const ranking = await page.evaluate(() => photoSearchResults);
    assert.ok(ranking.length > 0, "Actual OCR/tag search should find evidence-backed matches");
    assert.ok(ranking.every(item => item.method === "BM25 lexical relevance" && item.score > 0));
    assert.ok(ranking.every((item, index) => !index || ranking[index - 1].score >= item.score));
    await page.locator(".photo-card").first().getByRole("button", { name: "Flip", exact: true }).click();
    await page.screenshot({ path: screenshotPath.replace(/\.png$/, "-ranking.png"), fullPage: true, animations: "disabled" });
    await page.locator(".photo-card").first().getByRole("button", { name: "Image", exact: true }).click();
    await page.getByRole("searchbox", { name: "Find a photo", exact: true }).fill("");
    await page.getByLabel("Sort screenshots", { exact: true }).selectOption("newest");
    console.log(`Actual OCR/tag BM25 query returned ${ranking.length} ranked matches`);
  }
  if (process.env.YUMLOG_EXPECT_SCREENSHOT_ROOT) {
    assert.equal(await page.evaluate(() => state.screenshotGallery.directory), process.env.YUMLOG_EXPECT_SCREENSHOT_ROOT);
    assert.ok(!(await page.locator("#workspace-meta").textContent()).includes("\\dist\\"));
  }
  await page.screenshot({ path: screenshotPath, fullPage: true, animations: "disabled" });
  assert.deepEqual(errors, []);
  console.log("Landing flipcards display actual registered screenshots, decoded thumbnails, compact controls and working flip faces");
} else if (process.argv.includes("--profile-only")) {
  await page.screenshot({ path: screenshotPath, fullPage: true, animations: "disabled" });
  await page.setViewportSize({ width: 480, height: 760 });
  await page.locator("#library-toggle").click();
  await page.locator("#profile-button").click();
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), true);
  const modal = await page.locator("#profile-dialog").evaluate(node => ({
    width: node.getBoundingClientRect().width, viewport: document.documentElement.clientWidth,
    overflow: node.scrollWidth, client: node.clientWidth
  }));
  assert.ok(modal.width <= modal.viewport && modal.overflow <= modal.client);
  await page.screenshot({ path: screenshotPath.replace(/\.png$/, "-profile-mobile.png"), fullPage: true, animations: "disabled" });
  await page.keyboard.press("Escape");
  await page.locator("#library-toggle").click();
  assert.deepEqual(errors, []);
} else if (process.argv.includes("--library-only") || process.argv.includes("--image")) {
  await checkLibraries(process.argv.includes("--image"));
} else {
await page.getByRole("tab", { name: "Video", exact: true }).click();
await page.getByRole("heading", { name: "Capture Review", exact: true }).first().waitFor();
const labels = ["Video", "Screenshot", "Audio", "Transcript", "Agents", "Voices", "Insights", "bitcube", "Library", "Harvest", "Settings"];
assert.deepEqual((await page.getByRole("tab").locator("span").allTextContents()), labels);
const go = label => page.getByRole("tab", { name: label, exact: true }).click();
const originalVideoId = await page.evaluate(() => state.selectedId);
const video = page.locator("#player");
await page.waitForFunction(() => document.querySelector("#player")?.duration === 6, { timeout: 8000 });
await video.evaluate(async player => {
  player.muted = true;
  await player.play();
});
await page.waitForFunction(() => document.querySelector("#player").currentTime > 0.3);
await video.evaluate(player => player.pause());
console.log("Native video playback and decode passed");

await go("Screenshot");
await page.getByRole("region", { name: "Screenshot photo gallery" }).waitFor();
assert.equal(await page.locator(".photo-tile").count(), 48);
await page.getByRole("button", { name: "Next photos", exact: true }).click();
assert.equal(await page.locator(".photo-tile").count(), 3);
await page.getByRole("button", { name: "Previous photos", exact: true }).click();
const photoSearch = page.getByRole("searchbox", { name: "Find a photo" });
await photoSearch.fill("photo & quoted");
assert.equal(await page.locator(".photo-tile").count(), 1);
await page.locator(".photo-tile").click();
await page.waitForFunction(() => !pending && state.selectedSource?.kind === "image");
await page.locator(".photo-card").getByRole("button", { name: "Preview", exact: true }).click();
await page.waitForFunction(() => {
  const image = document.querySelector(".photo-preview img");
  return image?.complete && image.naturalWidth > 0;
});
assert.equal(await page.locator(".photo-preview img").getAttribute("alt"), "photo & quoted.PNG");
await checkImageZoom(page.locator(".photo-preview .image-preview"));
await page.getByRole("button", { name: "Close photo preview", exact: true }).click();
await photoSearch.fill("no-such-photo");
await page.getByText("No matching photos.", { exact: true }).waitFor();
await photoSearch.fill("");
await page.evaluate(videoId => run("select", { videoId }), originalVideoId);
await go("Screenshot");
await page.getByRole("button", { name: "Refresh photos", exact: true }).click();
await page.waitForFunction(() => document.querySelector("#workspace").getAttribute("aria-busy") === "false");
assert.equal(await page.locator(".frame-tile").count(), 4);
await page.waitForFunction(() => [...document.querySelectorAll(".frame-tile img")].every(img => img.complete && img.naturalWidth > 0));
await page.locator(".frame-tile").first().click();
await page.getByRole("button", { name: "Save a copy", exact: true }).waitFor();
await page.getByRole("button", { name: "Select image for analysis", exact: true }).waitFor();
await go("Audio");
await page.waitForFunction(() => document.querySelector("audio")?.duration > 5);
await page.getByAltText("Spectrogram showing audio frequencies over time").waitFor();
await go("Transcript");
await page.getByRole("button", { name: "View transcript", exact: true }).click();
await page.getByRole("button", { name: /Compare scenes across the recording/ }).click();
await page.waitForFunction(() => Math.abs(document.querySelector("#player").currentTime - 2) < 0.1);
await go("Agents");
await page.getByRole("button", { name: "Load capability catalog", exact: true }).click();
await page.locator(".capability").first().waitFor();
await go("Voices");
await page.getByRole("button", { name: "List installed voices", exact: true }).click();
await page.getByLabel("Installed Windows voice").waitFor();
await go("Insights");
await page.getByText("Frame size", { exact: true }).waitFor();
await go("Harvest");
await page.getByRole("button", { name: "Build Paperboy bundle", exact: true }).waitFor();
await page.locator("#flip").click();
await page.locator("#card[data-flipped=true]").waitFor();
await page.getByText("Harvest and delivery", { exact: true }).waitFor();
assert.equal(await page.locator("#tool-face").evaluate(node => node.inert), true);
await page.getByText("Full card JSON", { exact: true }).click();
const card = JSON.parse(await page.locator("#paperboy-face .code").textContent());
assert.equal(card.role, "video-workspace");
assert.equal(card.flipcard.tabs.length, labels.length);
await go("Settings");
await page.getByText("Workspace settings", { exact: true }).waitFor();
await page.locator("#flip").click();
await page.getByLabel("Output directory").waitFor();
await page.getByLabel("Screenshot photo directory").waitFor();
const size = page.getByLabel("Card size");
await size.selectOption("compact");
await page.locator("#card[data-size=compact]").waitFor();
await size.selectOption("wide");
await page.locator("#card[data-size=wide]").waitFor();
await go("Video");
await page.locator("#tab-video").focus();
await page.keyboard.press("ArrowRight");
assert.equal(await page.locator("#tab-screenshot").getAttribute("aria-selected"), "true");
await page.keyboard.press("End");
assert.equal(await page.locator("#tab-settings").getAttribute("aria-selected"), "true");
await go("Video");
await page.locator("#card").scrollIntoViewIfNeeded();
await page.evaluate(() => window.scrollTo(0, 0));
await page.screenshot({ path: screenshotPath, fullPage: true, animations: "disabled" });

await page.setViewportSize({ width: 480, height: 760 });
await page.getByRole("button", { name: "Toggle library", exact: true }).click();
await page.getByText("Project / Workspace", { exact: false }).waitFor();
await page.getByRole("button", { name: "New project", exact: true }).waitFor();
await page.getByRole("button", { name: "Refresh context", exact: true }).waitFor();
await page.getByLabel("Find a recording").fill("nonsense");
await page.getByText("No matching recordings.", { exact: true }).waitFor();
await page.getByRole("button", { name: "Toggle library", exact: true }).click();
const geometry = await page.locator("#card").evaluate(node => ({
  width: node.getBoundingClientRect().width,
  screen: document.documentElement.clientWidth,
  overflow: document.documentElement.scrollWidth,
  layout: getComputedStyle(node.querySelector(".card-body")).display,
  columns: getComputedStyle(node.querySelector(".card-body")).gridTemplateColumns.split(" ").length
}));
assert.ok(geometry.width <= geometry.screen && geometry.overflow === geometry.screen);
// Compact layout (42a0134 "Compress Yumlog Studio viewport layout") stacks faces and side pane in a one-column, two-row grid; "block" was the pre-42a0134 layout.
assert.equal(geometry.layout, "grid");
assert.equal(geometry.columns, 1, "Compact layout must stack the card body in a single column");
await go("Screenshot");
await page.getByRole("searchbox", { name: "Find a photo" }).fill("photo-00");
await page.locator(".photo-tile").click();
await page.locator(".photo-card").getByRole("button", { name: "Preview", exact: true }).click();
await page.waitForFunction(() => document.querySelector(".photo-preview img")?.naturalWidth > 0);
await checkImageZoom(page.locator(".photo-preview .image-preview"));
assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), true);
await page.screenshot({ path: screenshotPath.replace(/\.png$/, "-gallery.png"), fullPage: true, animations: "disabled" });
assert.deepEqual(errors, []);
console.log("All Studio tabs, keyboard navigation, Paperboy flip, native media, and adaptive layout passed");
}
await browser.close();
