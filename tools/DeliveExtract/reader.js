let database;

function wait(request) {
  return new Promise((resolve, reject) => {
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
}

async function openSnapshot() {
  const open = indexedDB.open('delive-app');
  open.onupgradeneeded = () => open.transaction.abort();
  database = await wait(open);
  const keys = await wait(database.transaction('sessions', 'readonly').objectStore('sessions').getAllKeys());
  const tags = database.objectStoreNames.contains('tags')
    ? (await wait(database.transaction('tags', 'readonly').objectStore('tags').get('all_tags')))?.data ?? []
    : [];
  // Do not read provider configuration or secrets. Topics are stored outside the IndexedDB snapshot.
  return { keys, tags };
}

async function readSession(key) {
  const record = await wait(database.transaction('sessions', 'readonly').objectStore('sessions').get(key));
  if (record?.id !== key) throw new Error('Inconsistent IndexedDB session');
  return JSON.stringify(record);
}
