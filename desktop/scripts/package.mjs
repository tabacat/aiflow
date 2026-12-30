// Packs the shell into out/takt-desktop-win32-x64/ (takt-desktop.exe with Electron next to it). CI copies that
// folder into the Velopack package as current\desktop\. VERSION (the app version from CI) becomes the shell version,
// in the numeric form a.b.c.d that the exe version resource takes (a pre-release 2.3.0-12.gabc1234 is 2.3.0.12).
import { packager } from "@electron/packager";
import { readFileSync } from "node:fs";
import { winVersion } from "../dist/winversion.js";

const pkg = JSON.parse(readFileSync(new URL("../package.json", import.meta.url), "utf8"));
const version = winVersion(process.env.VERSION || pkg.version);

const paths = await packager({
  dir: ".",
  name: "takt-desktop",
  executableName: "takt-desktop",
  platform: "win32",
  arch: "x64",
  out: "out",
  overwrite: true,
  // Windows reads the icon of the jump list itself: it must be a file, not an entry of the archive
  asar: { unpack: "plus.ico" },
  prune: true,
  icon: "assets/icon.ico",
  appVersion: version,
  buildVersion: version,
  appCopyright: "Takt",
  win32metadata: { ProductName: "Takt", FileDescription: "Takt", InternalName: "takt-desktop", CompanyName: "Takt" },
  // only dist/ (without tests), static/, assets/ and package.json go into the app: the shell has no runtime packages
  ignore: [/^\/node_modules(\/|$)/, /^\/src(\/|$)/, /^\/scripts(\/|$)/, /^\/out(\/|$)/, /^\/tsconfig\.json$/, /^\/\.gitignore$/, /\.test\.js$/, /\.map$/],
});
console.log(paths.join("\n"));
