// node tests/context-panel-thread-id.mjs
// Project threads can start with a client-side placeholder id. The panel must
// resolve the persisted conversation id from the sidebar row before asking the
// helper for a rollout.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {spawnSync} from 'node:child_process';

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cdu-thread-id-'));
const sample = JSON.parse(fs.readFileSync(new URL('../artifacts/context-sample.json', import.meta.url), 'utf8'));
const injection = fs.readFileSync(new URL('../context-panel.js', import.meta.url), 'utf8')
  .replace('__HELPER_CONFIG__', JSON.stringify({url: 'http://127.0.0.1:9/config?token=test'}));
const realId = '019ff09e-7b75-7ea3-a1fe-d67b53c5fd53';

try {
  const probe = `
    setTimeout(() => {
      const panel = document.getElementById('codex-context-panel');
      const pre = document.createElement('pre');
      pre.id = 'results';
      pre.textContent = JSON.stringify({url: window.__requestedUrl || '', mounted: !!panel});
      document.body.append(pre);
    }, 800);
  `;
  const html = `<!doctype html><html lang="en" style="color-scheme:dark"><head><meta charset="utf-8"><style>
    body{margin:0;background:#0a0a0a;color:#fff;font:14px "Segoe UI",sans-serif}
    .rail{width:320px;padding:16px}
    pre{display:none}
  </style></head><body>
    <div data-app-action-sidebar-thread-id="local:client-new-thread:fc25709b-d33a-40ef-b4ed-3d6494dfb845" data-sidebar-archive-thread-id="${realId}" data-app-action-sidebar-thread-selected="true" data-app-action-sidebar-thread-title="Project thread"><span data-app-action-sidebar-thread-title="Project thread">Project thread</span></div>
    <div class="_WorkspaceContent_test"><div class="rail"><div class="panel" data-summary-panel-variant><div>Changes</div></div></div></div>
    <script>
      const sample = ${JSON.stringify({...sample, hasConversation: true})};
      window.fetch = async (input) => {
        window.__requestedUrl = String(input);
        return {ok: true, json: async () => JSON.parse(JSON.stringify(sample))};
      };
    </script>
    <script>${injection}</script>
    <script>${probe}</script>
  </body></html>`;
  const file = path.join(dir, 'thread-id.html');
  fs.writeFileSync(file, html);
  const result = spawnSync('C:/Program Files/Google/Chrome/Application/chrome.exe', [
    '--headless=new', '--disable-gpu', '--no-first-run',
    `--user-data-dir=${path.join(dir, 'profile')}`,
    '--virtual-time-budget=4000', '--window-size=900,700', '--dump-dom',
    'file:///' + file.replaceAll('\\', '/'),
  ], {maxBuffer: 32 * 1024 * 1024, encoding: 'utf8', timeout: 30000});
  assert.equal(result.status, 0, result.stderr?.slice(-1000));
  const match = result.stdout.match(/<pre id="results">([\s\S]*?)<\/pre>/);
  assert.ok(match, 'thread-id probe missing');
  const data = JSON.parse(match[1].replaceAll('&quot;', '"').replaceAll('&amp;', '&').replaceAll('&lt;', '<').replaceAll('&gt;', '>'));
  const requested = new URL(data.url);
  assert.equal(requested.searchParams.get('threadId'), realId);
  assert.ok(data.mounted, 'panel did not mount for the project thread');
  console.log('Context panel thread id passed');
} finally {
  fs.rmSync(dir, {recursive: true, force: true, maxRetries: 5, retryDelay: 200});
}
