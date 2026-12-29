import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(scriptDir, "../..");
const iconsDir = path.join(repoRoot, "assets", "icons");

async function loadPlaywright() {
  const candidates = [
    path.join(repoRoot, "tools", "readme-shots", "node_modules", "playwright", "index.mjs"),
    path.join(repoRoot, "node_modules", "playwright", "index.mjs"),
  ];
  for (const candidate of candidates) {
    if (fs.existsSync(candidate)) {
      return await import(pathToFileURL(candidate).href);
    }
  }
  return await import("playwright");
}

function buildIco(frames) {
  const headerSize = 6;
  const dirEntrySize = 16;
  const dirSize = headerSize + frames.length * dirEntrySize;
  const totalSize = dirSize + frames.reduce((sum, f) => sum + f.data.length, 0);
  const buf = Buffer.alloc(totalSize);

  buf.writeUInt16LE(0, 0); // reserved
  buf.writeUInt16LE(1, 2); // type: 1 = ICO
  buf.writeUInt16LE(frames.length, 4);

  let offset = dirSize;
  for (let i = 0; i < frames.length; i++) {
    const { size, data } = frames[i];
    const entryOffset = headerSize + i * dirEntrySize;
    buf.writeUInt8(size >= 256 ? 0 : size, entryOffset);
    buf.writeUInt8(size >= 256 ? 0 : size, entryOffset + 1);
    buf.writeUInt8(0, entryOffset + 2); // color palette
    buf.writeUInt8(0, entryOffset + 3); // reserved
    buf.writeUInt16LE(1, entryOffset + 4); // color planes
    buf.writeUInt16LE(32, entryOffset + 6); // bits per pixel
    buf.writeUInt32LE(data.length, entryOffset + 8);
    buf.writeUInt32LE(offset, entryOffset + 12);
    data.copy(buf, offset);
    offset += data.length;
  }
  return buf;
}

async function renderSvgToPng(page, svgMarkup, size, { omitBackground = true, backgroundCss = "transparent" } = {}) {
  await page.setViewportSize({ width: size, height: size });
  const html = `<!doctype html>
<html>
<head>
<meta charset="utf-8">
<style>
  html, body {
    margin: 0;
    padding: 0;
    width: ${size}px;
    height: ${size}px;
    overflow: hidden;
    background: ${backgroundCss};
  }
  svg {
    display: block;
    width: ${size}px;
    height: ${size}px;
  }
</style>
</head>
<body>${svgMarkup}</body>
</html>`;
  await page.setContent(html, { waitUntil: "load" });
  return await page.screenshot({
    type: "png",
    omitBackground,
    clip: { x: 0, y: 0, width: size, height: size },
  });
}

function makeMaskableSvg(appSvg) {
  // Replace rounded tile rect with full-bleed background and scale inner artwork into the 80% maskable safe zone.
  const withoutOuterTile = appSvg.replace(
    /<rect x="2" y="2" width="124" height="124" rx="28"[^/]*\/>/,
    `<rect x="0" y="0" width="128" height="128" fill="url(#tile)"/>`
  );
  const defsEnd = withoutOuterTile.indexOf("</defs>");
  if (defsEnd === -1) return withoutOuterTile;
  const splitAt = defsEnd + "</defs>".length;
  const head = withoutOuterTile.slice(0, splitAt);
  const body = withoutOuterTile.slice(splitAt).replace(/<\/svg>\s*$/, "");
  const bgRect = `<rect x="0" y="0" width="128" height="128" fill="url(#tile)"/>`;
  const inner = body.replace(bgRect, "");
  return `${head}
  ${bgRect}
  <g transform="translate(64 64) scale(0.82) translate(-64 -64)">
    ${inner}
  </g>
</svg>`;
}

function writeOut(relPath, content) {
  const fullPath = path.join(repoRoot, relPath);
  fs.mkdirSync(path.dirname(fullPath), { recursive: true });
  fs.writeFileSync(fullPath, content);
  console.log(`wrote ${relPath} (${content.length} bytes)`);
}

async function main() {
  const appSvg = fs.readFileSync(path.join(iconsDir, "takt-app.svg"), "utf8");
  const markDarkSvg = fs.readFileSync(path.join(iconsDir, "takt-mark-dark.svg"), "utf8");
  const markLightSvg = fs.readFileSync(path.join(iconsDir, "takt-mark-light.svg"), "utf8");
  const faviconSvg = fs.readFileSync(path.join(iconsDir, "favicon.svg"), "utf8");

  const { chromium } = await loadPlaywright();
  let browser;
  try {
    browser = await chromium.launch({ headless: true });
  } catch {
    try {
      browser = await chromium.launch({ headless: true, channel: "msedge" });
    } catch {
      browser = await chromium.launch({ headless: true, channel: "chrome" });
    }
  }
  try {
    const context = await browser.newContext({ deviceScaleFactor: 1 });
    const page = await context.newPage();

    // Multi-resolution .ico (16..256)
    const icoSizes = [16, 24, 32, 48, 64, 128, 256];
    const icoFrames = [];
    for (const size of icoSizes) {
      const data = await renderSvgToPng(page, appSvg, size);
      icoFrames.push({ size, data });
    }
    const icoBuf = buildIco(icoFrames);
    writeOut("dotnet/src/Aiflow/takt.ico", icoBuf);
    writeOut("desktop/assets/icon.ico", icoBuf);

    // PWA PNGs
    writeOut("dotnet/src/Aiflow.Web/Panel/web/icon-192.png", await renderSvgToPng(page, appSvg, 192));
    writeOut("dotnet/src/Aiflow.Web/Panel/web/icon-512.png", await renderSvgToPng(page, appSvg, 512));
    const maskableSvg = makeMaskableSvg(appSvg);
    writeOut(
      "dotnet/src/Aiflow.Web/Panel/web/icon-maskable-512.png",
      await renderSvgToPng(page, maskableSvg, 512, { omitBackground: false, backgroundCss: "#10141C" })
    );

    // Adaptive favicon SVG
    writeOut("dotnet/src/Aiflow.Web/Panel/web/favicon.svg", faviconSvg);

    // Tray PNGs (64x64 transparent for crisp DPI scaling on Windows)
    writeOut("dotnet/src/Aiflow.Service/Desktop/tray-dark.png", await renderSvgToPng(page, markDarkSvg, 64));
    writeOut("dotnet/src/Aiflow.Service/Desktop/tray-light.png", await renderSvgToPng(page, markLightSvg, 64));
  } finally {
    await browser.close();
  }
}

await main();
