const { app, BrowserWindow } = require('electron');
const fs = require('node:fs');
const path = require('node:path');

const [, , sourceArg, outputArg] = process.argv;
if (!sourceArg || !outputArg || process.argv.length !== 4) {
  console.error('Usage: electron.exe tools/DeliveExtract <Delive/IndexedDB> <new-output.json>');
  app.exit(2);
} else {
  run().catch(error => {
    // Paths, stored values, and Chromium exception messages can contain private data.
    console.error(`Extraction failed: ${error.code ?? error.name}. Check the source and destination, or retry when Delive is idle.`);
    app.exit(1);
  });
}

async function run() {
  const source = fs.realpathSync(sourceArg);
  const sourceProfile = path.dirname(source);
  const output = path.join(fs.realpathSync(path.dirname(outputArg)), path.basename(outputArg));
  const relative = path.relative(sourceProfile, output);
  if (!path.isAbsolute(relative) && !relative.startsWith(`..${path.sep}`)) {
    throw Object.assign(new Error(), { code: 'OUTPUT_INSIDE_SOURCE' });
  }
  if (fs.existsSync(output)) throw Object.assign(new Error(), { code: 'OUTPUT_EXISTS' });
  const profile = fs.mkdtempSync(path.join(path.dirname(output), 'delive-profile-'));
  const temporary = path.join(profile, 'extract.json');
  let window;
  try {
    const index = path.join(profile, 'IndexedDB');
    fs.mkdirSync(index);
    const stores = [
      [path.join(source, 'file__0.indexeddb.leveldb'), path.join(index, 'file__0.indexeddb.leveldb')],
      [path.join(source, 'file__0.indexeddb.blob'), path.join(index, 'file__0.indexeddb.blob')],
    ];
    const storage = path.join(sourceProfile, 'Local Storage', 'leveldb');
    const hasStorage = fs.existsSync(storage);
    if (hasStorage) {
      fs.mkdirSync(path.join(profile, 'Local Storage'));
      stores.push([storage, path.join(profile, 'Local Storage', 'leveldb')]);
    } else {
      console.error('No sibling Local Storage/leveldb: project definitions may be absent.');
    }
    const before = fingerprint(stores);
    for (const [from, to] of stores) {
      fs.cpSync(from, to, { recursive: true, filter: file => !ignored(file) });
    }
    if (before !== fingerprint(stores) || hasStorage !== fs.existsSync(storage)) {
      throw Object.assign(new Error(), { code: 'SOURCE_CHANGED_DURING_COPY' });
    }

    app.setPath('userData', profile);
    app.setPath('sessionData', profile);
    app.commandLine.appendSwitch('disable-background-networking');
    app.commandLine.appendSwitch('host-resolver-rules', 'MAP * ~NOTFOUND');
    await app.whenReady();
    window = new BrowserWindow({ show: false, webPreferences: { sandbox: true } });
    window.webContents.session.webRequest.onBeforeRequest({ urls: ['http://*/*', 'https://*/*', 'ws://*/*', 'wss://*/*'] }, (_, done) => done({ cancel: true }));
    await window.loadFile(path.join(__dirname, 'reader.html'));
    const execute = script => window.webContents.executeJavaScript(script);
    // Read one value per IPC call so large backups never need a giant JSON.stringify.
    const metadata = await execute('openSnapshot()');
    const fd = fs.openSync(temporary, 'wx');
    try {
      const header = { version: '5.0', schemaVersion: 5, exportedAt: new Date().toISOString(), topics: metadata.topics, settings: metadata.settings };
      fs.writeFileSync(fd, `${JSON.stringify(header).slice(0, -1)},"sessions":[`);
      for (let i = 0; i < metadata.keys.length; i++) {
        const json = await execute(`readSession(${JSON.stringify(metadata.keys[i])})`);
        fs.writeFileSync(fd, `${i ? ',' : ''}${json}`);
      }
      fs.writeFileSync(fd, ']}');
    } finally {
      fs.closeSync(fd);
    }
    fs.copyFileSync(temporary, output, fs.constants.COPYFILE_EXCL);
    console.log(`Extracted ${metadata.keys.length} sessions and ${metadata.topics.length} project definitions.`);
  } finally {
    window?.destroy();
    try { fs.rmSync(profile, { recursive: true, force: true }); }
    catch { console.error('The temporary Chromium profile is still in use; delete it after Electron exits.'); }
  }
  app.exit(0);
}

function ignored(file) {
  return ['LOCK', 'LOG', 'LOG.old'].includes(path.basename(file));
}

function fingerprint(stores) {
  return JSON.stringify(stores.flatMap(([base]) => {
    return fs.readdirSync(base, { recursive: true, withFileTypes: true })
      .filter(entry => entry.isFile() && !ignored(entry.name))
      .map(entry => {
        const file = path.join(entry.parentPath, entry.name);
        const stat = fs.statSync(file);
        return [file, stat.size, stat.mtimeMs];
      });
  }).sort());
}
