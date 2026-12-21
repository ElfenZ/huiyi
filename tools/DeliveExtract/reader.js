let database;

function wait(request) {
  return new Promise((resolve, reject) => {
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
}

function pick(value, keys) {
  if (!value || typeof value !== 'object') return value;
  return Object.fromEntries(keys.map(key => [key, value[key]]));
}

function pickRows(value, keys) {
  return Array.isArray(value) ? value.map(row => pick(row, keys)) : undefined;
}

function projectAsrSettings(settings) {
  if (!settings || typeof settings !== 'object') return undefined;
  const known = new Set(['soniox', 'volc', 'groq', 'siliconflow', 'mistral', 'deepgram', 'assemblyai',
    'elevenlabs', 'gladia', 'cloudflare', 'local_openai', 'local_whisper_cpp', 'openai', 'openai-compatible',
    'custom', 'deepseek', 'dashscope', 'aliyun']);
  const vendorId = id => known.has(id) ? id : 'unknown';
  const isString = value => typeof value === 'string';
  const hints = value => Array.isArray(value) ? value.filter(isString) : undefined;
  const providerConfigs = [];
  for (const id of Object.keys(settings.providerConfigs ?? {})) {
    const vendor = vendorId(id);
    if (vendor === 'unknown') { providerConfigs.push([vendor, {}]); continue; }
    const config = settings.providerConfigs[id];
    const fields = ['model', 'language'];
    if (['local_openai', 'openai-compatible', 'custom'].includes(vendor)) fields.push('baseUrl');
    if (['dashscope', 'aliyun'].includes(vendor)) fields.push('workspace', 'region');
    const params = Object.fromEntries(fields.filter(key => isString(config?.[key])).map(key => [key, config[key]]));
    params.languageHints = hints(config?.languageHints);
    providerConfigs.push([vendor, params]);
  }
  return {
    currentVendor: isString(settings.currentVendor) ? vendorId(settings.currentVendor) : undefined,
    languageHints: hints(settings.languageHints),
    providerConfigs: Object.fromEntries(providerConfigs),
  };
}

async function readAsrSettings() {
  // Delive uses localStorage as the source of truth and mirrors it to IndexedDB.
  // Select fields in this sandbox before returning anything across IPC. Never open the credential store.
  const stored = localStorage.getItem('desktoplive_settings');
  if (stored != null) return projectAsrSettings(JSON.parse(stored));
  if (!database.objectStoreNames.contains('settings')) return undefined;
  const row = await wait(database.transaction('settings', 'readonly').objectStore('settings').get('app_settings'));
  return projectAsrSettings(row?.data);
}

async function openSnapshot() {
  const open = indexedDB.open('delive-app');
  open.onupgradeneeded = () => open.transaction.abort();
  database = await wait(open);
  const keys = await wait(database.transaction('sessions', 'readonly').objectStore('sessions').getAllKeys());
  // Read only the project and application settings keys. Do not enumerate storage.
  const stored = localStorage.getItem('desktoplive_topics');
  const topics = stored == null ? [] : JSON.parse(stored);
  if (!Array.isArray(topics)) throw new Error('Invalid Delive projects');
  return { keys, topics: pickRows(topics, ['id', 'name', 'parentId']), settings: await readAsrSettings() };
}

async function readSession(key) {
  const record = await wait(database.transaction('sessions', 'readonly').objectStore('sessions').get(key));
  if (record?.id !== key) throw new Error('Inconsistent IndexedDB session');
  const notes = pick(record.postProcess, ['summary', 'status', 'generatedAt', 'actionItems', 'titleSuggestion']);
  if (notes && typeof notes === 'object') notes.chapters = pickRows(record.postProcess.chapters, ['title', 'summary', 'startMs']);
  // Project arrays are authoritative even when empty. Keep topicId for records in the old format.
  return JSON.stringify({
    ...pick(record, ['id', 'title', 'createdAt', 'date', 'time', 'duration', 'transcript', 'topicId', 'defaultSaveProjectId']),
    projectIds: Array.isArray(record.projectIds) ? record.projectIds.filter(id => typeof id === 'string') : undefined,
    translatedTranscript: pick(record.translatedTranscript, ['text', 'targetLanguage']),
    segments: pickRows(record.segments, ['text', 'translatedText', 'startMs', 'endMs', 'speakerId', 'language', 'isFinal']),
    speakers: pickRows(record.speakers, ['id', 'label', 'displayName']),
    sourceMeta: pick(record.sourceMeta, ['captureMode', 'audioFileName']),
    postProcess: notes,
  });
}
