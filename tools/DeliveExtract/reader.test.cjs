const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const project = vm.runInNewContext(fs.readFileSync(path.join(__dirname, 'reader.js'), 'utf8') + '\nprojectAsrSettings');

test('extracts only ASR parameters without inspecting credential fields', () => {
  const forbidden = () => { throw new Error('credential fields must not be read'); };
  const input = {
    currentVendor: 'deepgram',
    get apiKey() { return forbidden(); },
    providerConfigs: {
      deepgram: { model: 'nova-3', languageHints: ['en'], get apiKey() { return forbidden(); } },
      volc: { language: 'zh', get accessKey() { return forbidden(); }, get appKey() { return forbidden(); } },
      local_openai: { baseUrl: 'http://127.0.0.1:11434', model: 'whisper' },
      arbitrary: { get apiKey() { return forbidden(); } },
    },
  };
  assert.deepEqual(JSON.parse(JSON.stringify(project(input))), {
    currentVendor: 'deepgram', providerConfigs: {
      deepgram: { model: 'nova-3', languageHints: ['en'] },
      volc: { language: 'zh' },
      local_openai: { baseUrl: 'http://127.0.0.1:11434', model: 'whisper' },
      unknown: {},
    },
  });
});
