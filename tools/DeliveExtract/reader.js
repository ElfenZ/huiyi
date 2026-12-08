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

async function openSnapshot() {
  const open = indexedDB.open('delive-app');
  open.onupgradeneeded = () => open.transaction.abort();
  database = await wait(open);
  const keys = await wait(database.transaction('sessions', 'readonly').objectStore('sessions').getAllKeys());
  // Read only the project key. The same LevelDB also stores unrelated private settings.
  const stored = localStorage.getItem('desktoplive_topics');
  const topics = stored == null ? [] : JSON.parse(stored);
  if (!Array.isArray(topics)) throw new Error('Invalid Delive projects');
  return { keys, topics: pickRows(topics, ['id', 'name', 'parentId']) };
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
