// node tests/voice-current-layout.mjs [screenshot-output-directory]
// Codex 26.1201.5006: webview/assets/async/409850.9de58011b0.js (iw9t),
// BSnr renders section/header, ZEx5 renders the rounded group, AWNZ renders rows.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {spawnSync} from 'node:child_process';

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cdu-voice-current-'));
const injection = fs.readFileSync(new URL('../injection.js', import.meta.url), 'utf8')
  .replace('__CONNECT_INFO__', JSON.stringify({websocketUrl: 'ws://127.0.0.1:9/dictation', protocols: []}))
  .replace('__HELPER_CONFIG__', JSON.stringify({url: 'http://127.0.0.1:9/config?token=test'}));

try {
  const mock = `
    const posts = [];
    window.__CODEX_DICTATION_ASR_VERSION__ = '71';
    window.fetch = async (url, options = {}) => {
      if (options.method === 'POST') posts.push(JSON.parse(options.body));
      return {ok: true, json: async () => ({provider: 'aliyun', workspaceId: 'ws-offline', hasApiKey: false, ready: true, title: {mode: 'off'}})};
    };
  `;
  const probe = `
    setTimeout(async () => {
      const asr = document.querySelector('[data-codex-dictation-asr-settings]');
      const title = document.querySelector('[data-codex-title-settings]');
      const context = document.querySelector('[data-codex-context-settings]');
      const native = document.querySelector('#dictation-card');
      const recordings = document.querySelector('#recordings');
      const toggle = recordings.querySelector('[data-codex-dictation-recordings-toggle]');
      const rows = Array.from(recordings.querySelectorAll('[data-recording-row]'));
      const rect = element => element.getBoundingClientRect();
      const mounted = {
        count: document.querySelectorAll('[data-codex-dictation-asr-settings],[data-codex-title-settings],[data-codex-context-settings]').length,
        cardShells: [asr, title, context].every(card => card?.classList.contains('rounded-2xl')),
        siblings: !!asr && native.nextElementSibling === asr && asr.nextElementSibling === title && title.nextElementSibling === context,
        noOverlap: !!asr && rect(asr).top >= rect(native).bottom && rect(title).top >= rect(asr).bottom && rect(context).top >= rect(title).bottom && rect(recordings).top >= rect(context).bottom,
        cardGaps: !!asr && [rect(asr).top - rect(native).bottom, rect(title).top - rect(asr).bottom, rect(context).top - rect(title).bottom],
        collapsed: rows.every(row => getComputedStyle(row).display === 'none'),
        toggleInHeader: !!toggle && toggle.parentElement === recordings.firstElementChild,
        toggleText: toggle?.textContent,
      };
      toggle?.click();
      const expanded = rows.every(row => getComputedStyle(row).display !== 'none') && toggle?.getAttribute('aria-expanded') === 'true';
      toggle?.click();
      const collapsedAgain = rows.every(row => getComputedStyle(row).display === 'none') && toggle?.getAttribute('aria-expanded') === 'false';
      const form = asr?.querySelector('[data-asr-form]');
      if (form) {
        form.elements.provider.value = 'doubaoime';
        form.elements.provider.dispatchEvent(new Event('change'));
        form.dispatchEvent(new Event('submit', {cancelable: true, bubbles: true}));
      }
      await new Promise(resolve => setTimeout(resolve, 50));
      const data = {mounted, expanded, collapsedAgain, posts, saved: asr?.querySelector('[data-asr-status]')?.textContent};
      const pre = document.createElement('pre');
      pre.id = 'results';
      pre.textContent = JSON.stringify(data);
      document.body.append(pre);
    }, 2200);
  `;
  const html = `<!doctype html><html lang="en" style="color-scheme:dark"><head><meta charset="utf-8"><style>
    body{background:#0a0a0a;color:#eee;font:14px/20px "Segoe UI",sans-serif;padding:24px;width:880px;box-sizing:border-box}
    section{display:flex;flex-direction:column;margin-bottom:24px}
    .header{display:flex;align-items:center;justify-content:space-between;padding-bottom:6px}
    h2{font-size:16px;line-height:24px;margin:0;font-weight:500}
    .rounded-2xl{display:flex;flex-direction:column;border:1px solid #292929;border-radius:16px;background:#151515;overflow:hidden}
    .settings-row{display:flex;justify-content:space-between;align-items:center;gap:24px;padding:12px 16px}
    .settings-row + .settings-row{border-top:1px solid #292929}
    .label{display:flex;flex-direction:column;gap:2px}
    .description{font-size:12px;color:#aaa}
    button{font:inherit;border:0;border-radius:8px;background:#252525;color:#eee;padding:6px 10px}
    pre{display:none}
  </style></head><body>
    <h1>Voice</h1>
    <section>
      <div class="header"><div><h2>Dictation</h2></div></div>
      <div id="dictation-card" class="rounded-2xl"><div class="settings-row"><div class="label"><div>Dictation unavailable</div><div class="description">Dictation is not available in your current configuration</div></div></div></div>
    </section>
    <section id="recordings">
      <div class="header"><div><h2>Recent recordings</h2><div class="description">Last 20 recordings on this device</div></div></div>
      <div class="rounded-2xl">
        <div class="settings-row" data-recording-row><div class="label"><div>First recording</div><div class="description"><time datetime="2026-12-06T00:00:00Z">Dec 6</time></div></div><div><button type="button">Recording actions</button></div></div>
        <div class="settings-row" data-recording-row><div class="label"><div>Second recording</div><div class="description"><time datetime="2026-12-05T00:00:00Z">Dec 5</time></div></div><div><button type="button">Recording actions</button></div></div>
      </div>
    </section>
    <script>${mock}</script><script>${injection}</script><script>${probe}</script>
  </body></html>`;
  const file = path.join(dir, 'current.html');
  fs.writeFileSync(file, html);
  const args = ['--headless=new', '--disable-gpu', '--no-first-run', `--user-data-dir=${path.join(dir, 'profile')}`, '--virtual-time-budget=5000', '--window-size=980,1500', '--dump-dom'];
  if (process.argv[2]) {
    fs.mkdirSync(process.argv[2], {recursive: true});
    args.push('--screenshot=' + path.resolve(process.argv[2], 'voice-current-layout.png'));
  }
  args.push('file:///' + file.replaceAll('\\', '/'));
  const result = spawnSync('C:/Program Files/Google/Chrome/Application/chrome.exe', args, {maxBuffer: 16 * 1024 * 1024, encoding: 'utf8', timeout: 30000});
  assert.equal(result.status, 0, result.stderr?.slice(-1000));
  const match = result.stdout.match(/<pre id="results">([\s\S]*?)<\/pre>/);
  assert.ok(match, 'current Voice probe missing');
  const data = JSON.parse(match[1].replaceAll('&quot;', '"').replaceAll('&amp;', '&').replaceAll('&lt;', '<').replaceAll('&gt;', '>'));
  console.log('Current Voice probe:', JSON.stringify(data));
  assert.equal(data.mounted.count, 3, 'settings cards missing or duplicated after remount');
  assert.ok(data.mounted.cardShells, 'settings cloned the native row instead of its rounded card');
  assert.ok(data.mounted.siblings, 'settings were inserted inside the native row group');
  assert.ok(data.mounted.noOverlap, 'settings cards overlap');
  assert.deepEqual(data.mounted.cardGaps, [6, 6, 6], 'settings cards lost native stack spacing');
  assert.ok(data.mounted.toggleInHeader, 'recordings toggle is missing from the section header');
  assert.equal(data.mounted.toggleText, 'Show 2 recordings');
  assert.ok(data.mounted.collapsed && data.expanded && data.collapsedAgain, 'recordings do not collapse and expand');
  assert.deepEqual(data.posts, [{provider: 'doubaoime', workspaceId: null, volcResourceId: null, apiKey: '', dictionary: []}], 'wrong ASR settings payload');
  assert.equal(data.saved, 'Configured', 'ASR settings did not save');
  console.log('Current Voice layout passed.');
} finally {
  fs.rmSync(dir, {recursive: true, force: true, maxRetries: 5, retryDelay: 200});
}
