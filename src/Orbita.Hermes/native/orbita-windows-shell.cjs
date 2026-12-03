const { app, shell } = require('electron');
const { existsSync, mkdirSync, realpathSync, renameSync } = require('node:fs');
const path = require('node:path');

const ORBITA_APP_ID = 'local.orbita.studio';

function launchDetails() {
  const launcher = process.env.ORBITA_WINDOWS_LAUNCHER;
  const systemRoot = process.env.SystemRoot;
  if (!launcher || !systemRoot) return null;
  return {
    target: path.join(systemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe'),
    args: `-NoLogo -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "${launcher}"`,
    cwd: path.dirname(path.dirname(launcher))
  };
}

function sameFile(left, right) {
  if (!left || !right) return false;
  try { return realpathSync(left).toLowerCase() === realpathSync(right).toLowerCase(); }
  catch { return path.normalize(left).toLowerCase() === path.normalize(right).toLowerCase(); }
}

function registerStartMenu(icon) {
  const programs = process.env.ORBITA_WINDOWS_PROGRAMS;
  const launch = launchDetails();
  if (!programs || !launch || !icon || !existsSync(icon)) return;

  mkdirSync(programs, { recursive: true });
  const shortcut = path.join(programs, 'Orbita Studio.lnk');
  const previous = existsSync(shortcut) ? shell.readShortcutLink(shortcut) : null;
  if (previous && previous.appUserModelId !== ORBITA_APP_ID && !sameFile(previous.target, app.getPath('exe'))) {
    throw new Error('O nome Orbita Studio já está em uso no menu Iniciar.');
  }
  if (!previous || !sameFile(previous.target, launch.target) || previous.args !== launch.args ||
      !sameFile(previous.icon, icon) || previous.appUserModelId !== ORBITA_APP_ID) {
    if (!shell.writeShortcutLink(shortcut, {
      ...launch, description: 'Abrir o Orbita Studio', icon, iconIndex: 0, appUserModelId: ORBITA_APP_ID
    })) throw new Error('Não foi possível registrar o atalho do Orbita Studio.');
  }

  const legacy = path.join(programs, 'Electron.lnk');
  if (!existsSync(legacy)) return;
  const old = shell.readShortcutLink(legacy);
  const originalRuntime = path.join(path.dirname(app.getPath('exe')), 'electron.exe');
  if (old.appUserModelId === ORBITA_APP_ID && sameFile(old.target, originalRuntime)) {
    renameSync(legacy, path.join(programs, 'Electron.lnk.orbita-legacy'));
  }
}

function attachOrbitaWindowsShell(icon, log) {
  if (process.platform !== 'win32' || process.env.ORBITA_STUDIO_DESKTOP !== '1') return;
  const launch = launchDetails();
  const refreshShortcut = () => {
    try { registerStartMenu(icon); }
    catch (error) { log(`[orbita] ${error.message}`); }
  };
  app.on('browser-window-created', (_event, window) => {
    window.setAppDetails({
      appId: ORBITA_APP_ID, appIconPath: icon, appIconIndex: 0,
      ...(launch ? { relaunchCommand: `"${launch.target}" ${launch.args}`, relaunchDisplayName: 'Orbita Studio' } : {})
    });
    // Electron can register its own shortcut during native window startup.
    window.webContents.once('did-finish-load', refreshShortcut);
  });
  void app.whenReady().then(refreshShortcut);
}

module.exports = { attachOrbitaWindowsShell };

if (process.argv.includes('--register-orbita-start-menu')) {
  app.whenReady().then(() => registerStartMenu(process.env.ORBITA_WINDOWS_ICON)).then(() => app.exit(0), error => {
    console.error(error.message);
    app.exit(1);
  });
}
