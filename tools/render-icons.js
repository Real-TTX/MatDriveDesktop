// Renders the MatDrive logo (branding/*.svg, a copy of MatDrive's docs/logo – Matthix.Apps docs/ICONS.md) into every file the app needs, with Playwright's headless shell.
//
//   cd tools && npm install && node render-icons.js
//
// Sources (never drawn here: copied from the MatDrive repository, the product's source):
//   icon.svg        the tile (MatDrive/docs/logo/matdrive-mark.svg)            app icon in every size, window logo, the Windows tray mark
//   icon-bleed.svg  the tile without its rounding (matdrive-maskable.svg)       full-bleed PNGs (home screens)
//   icon-tray.svg   one colour, no tile (matdrive-mono.svg, black)             macOS menu bar (template image: the system paints it)
//   logo-full.svg   icon and word mark (matdrive-logo.svg)                     README
// Output:
//   branding/png/*                         every size as PNG (the macOS packaging script builds the .icns from them)
//   src/MatDriveDesktop/Assets/matdrive.ico  Windows program and window icon (16-256)
//   src/MatDriveDesktop/Assets/*.png        window logo, tray marks (the states are drawn at run time: Tray/TrayIcons.cs)
'use strict';

const fs = require('fs');
const path = require('path');
const { chromium } = require('playwright-core');

const root = path.resolve(__dirname, '..');
const branding = path.join(root, 'branding');
const pngDir = path.join(branding, 'png');
const appAssets = path.join(root, 'src', 'MatDriveDesktop', 'Assets');

const svg = (name) => fs.readFileSync(path.join(branding, name), 'utf8');

// An SVG drawn at a size, optionally scaled inside the canvas (macOS icons keep a margin around the tile).
function page(source, size, scale = 1) {
  const inner = size * scale;
  const offset = (size - inner) / 2;
  const sized = source
    .replace(/<svg([^>]*?)\swidth="[^"]*"/, '<svg$1')
    .replace(/<svg([^>]*?)\sheight="[^"]*"/, '<svg$1')
    .replace('<svg', `<svg width="${inner}" height="${inner}"`);
  return `<!doctype html><html><head><style>html,body{margin:0;padding:0;background:transparent}` +
    `div{position:absolute;left:${offset}px;top:${offset}px;width:${inner}px;height:${inner}px}svg{display:block}</style></head>` +
    `<body><div>${sized}</div></body></html>`;
}

async function render(browser, source, size, scale = 1) {
  const context = await browser.newContext({ viewport: { width: size, height: size }, deviceScaleFactor: 1 });
  const tab = await context.newPage();
  await tab.setContent(page(source, size, scale));
  const bytes = await tab.screenshot({ omitBackground: true, clip: { x: 0, y: 0, width: size, height: size } });
  await context.close();
  return bytes;
}

// ICO with PNG entries (Windows Vista and later).
function ico(images) {
  const header = Buffer.alloc(6 + 16 * images.length);
  header.writeUInt16LE(0, 0);
  header.writeUInt16LE(1, 2);
  header.writeUInt16LE(images.length, 4);
  let offset = header.length;
  images.forEach(({ size, bytes }, i) => {
    const at = 6 + 16 * i;
    header.writeUInt8(size >= 256 ? 0 : size, at);
    header.writeUInt8(size >= 256 ? 0 : size, at + 1);
    header.writeUInt8(0, at + 2);
    header.writeUInt8(0, at + 3);
    header.writeUInt16LE(1, at + 4);
    header.writeUInt16LE(32, at + 6);
    header.writeUInt32LE(bytes.length, at + 8);
    header.writeUInt32LE(offset, at + 12);
    offset += bytes.length;
  });
  return Buffer.concat([header, ...images.map((image) => image.bytes)]);
}

(async () => {
  for (const dir of [pngDir, appAssets]) fs.mkdirSync(dir, { recursive: true });
  const browser = await chromium.launch({ ...__launchTarget('msedge'), headless: true });
  try {
    const icon = svg('icon.svg');
    const bleed = svg('icon-bleed.svg');
    const tray = svg('icon-tray.svg');

    // App icon in every size.
    const sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256, 512, 1024];
    const bySize = {};
    for (const size of sizes) {
      bySize[size] = await render(browser, icon, size);
      fs.writeFileSync(path.join(pngDir, `matdrive-${size}.png`), bySize[size]);
    }

    // macOS app icon: the tile keeps Apple's margin (824 of 1024).
    for (const size of [16, 32, 64, 128, 256, 512, 1024]) {
      fs.writeFileSync(path.join(pngDir, `matdrive-mac-${size}.png`), await render(browser, icon, size, 0.805));
    }

    // Windows program icon.
    const icoSizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
    fs.writeFileSync(path.join(appAssets, 'matdrive.ico'), ico(icoSizes.map((size) => ({ size, bytes: bySize[size] }))));
    fs.writeFileSync(path.join(appAssets, 'logo-256.png'), bySize[256]);
    fs.writeFileSync(path.join(appAssets, 'logo-64.png'), bySize[64]);

    // Tray marks: Windows the colour tile (light and dark task bars), macOS the template glyph (64 px, the state is drawn into it at run time).
    fs.writeFileSync(path.join(appAssets, 'tray-windows.ico'), ico([16, 20, 24, 32].map((size) => ({ size, bytes: bySize[size] }))));
    fs.writeFileSync(path.join(appAssets, 'tray-macos.png'), await render(browser, tray, 64, 0.94));
    fs.writeFileSync(path.join(pngDir, 'matdrive-tray-64.png'), await render(browser, tray, 64, 0.94));

    // The full-bleed tile (home screens, maskable).
    for (const size of [180, 192, 512]) {
      fs.writeFileSync(path.join(pngDir, `matdrive-bleed-${size}.png`), await render(browser, bleed, size));
    }

    const context = await browser.newContext({ viewport: { width: 640, height: 160 } });
    const tab = await context.newPage();
    await tab.setContent(`<!doctype html><html><body style="margin:0;background:transparent">${svg('logo-full.svg').replace('<svg', '<svg width="640" height="160"')}</body></html>`);
    fs.writeFileSync(path.join(pngDir, 'matdrive-full.png'), await tab.screenshot({ omitBackground: true, clip: { x: 0, y: 0, width: 640, height: 160 } }));
    await context.close();

    console.log('Icons written to', pngDir, appAssets);
  } finally {
    await browser.close();
  }
})().catch((error) => {
  console.error(error);
  process.exit(1);
});

// On Windows, Playwright's own headless shell instead of Edge/Chrome: at start-up Edge checks whether the
// Windows account has a blank password by signing in without one, and that counts as a failed logon.
// Playwright gives every launch a fresh profile, so every run costs one, and ten lock the account.
// Elsewhere (CI on Linux) the channel stays as it was; on Windows without a headless shell it stops.
function __launchTarget(channel) {
  if (process.platform !== 'win32') return channel ? { channel } : {};
  const fs = process.getBuiltinModule('fs'), path = process.getBuiltinModule('path');
  const custom = process.env.PLAYWRIGHT_BROWSERS_PATH;
  const root = custom && custom !== '0' ? custom : path.join(process.env.LOCALAPPDATA || '', 'ms-playwright');
  const shells = fs.existsSync(root) ? fs.readdirSync(root).filter(d => d.startsWith('chromium_headless_shell-')) : [];
  shells.sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]));
  for (const d of shells) {
    const exe = path.join(root, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe');
    if (fs.existsSync(exe)) return { executablePath: exe };
  }
  throw new Error(`No Playwright headless shell under ${root}: run "npx playwright-core install chromium-headless-shell" (never Edge or Chrome on Windows).`);
}
