// node tests/context-panel-live-speed.mjs
// The panel must show a moving estimate while an assistant message streams,
// then settle on the measured value once the turn lands.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {spawnSync} from 'node:child_process';

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cdu-context-speed-'));
const sample = JSON.parse(fs.readFileSync(new URL('../artifacts/context-sample.json', import.meta.url), 'utf8'));
const injection = fs.readFileSync(new URL('../context-panel.js', import.meta.url), 'utf8')
  .replace('__HELPER_CONFIG__', JSON.stringify({url: 'http://127.0.0.1:9/config?token=test'}));

try {
  const probe = `
    setTimeout(async () => {
      const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
      const speed = () => document.querySelector('.ccp-speed-val')?.textContent || '';
      const shown = () => {
        const row = document.querySelector('#codex-context-panel .ccp-speed');
        return !!row && getComputedStyle(row).display !== 'none';
      };
      let node = document.getElementById('stream');
      const chunk = '这是持续流入输入框的流式测试文本，';
      const seen = [];
      const initialHidden = !shown();
      for (let i = 0; i < 12; i += 1) {
        node.textContent += chunk;
        if (i === 8) {
          const rebuilt = node.cloneNode(true);
          node.replaceWith(rebuilt);
          node = rebuilt;
        }
        await wait(120);
        seen.push(speed());
      }
      const afterRebuild = seen.slice(9);
      const live = [...new Set(seen.filter((value) => value.includes('≈')))];
      await wait(3500);
      const hiddenAfter = !shown();
      const pre = document.createElement('pre');
      pre.id = 'results';
      pre.textContent = JSON.stringify({initialHidden, live, afterRebuild, hiddenAfter});
      document.body.append(pre);
    }, 1200);
  `;
  const html = `<!doctype html><html lang="en" style="color-scheme:dark"><head><meta charset="utf-8"><style>
    body{margin:0;background:#0a0a0a;color:#fff;font:14px "Segoe UI",sans-serif}
    #stream{width:520px;min-height:24px;white-space:pre-wrap}
    .rail{width:320px;padding:16px}
    pre{display:none}
  </style></head><body>
    <div data-app-action-sidebar-thread-selected="true" data-app-action-sidebar-thread-id="local:019ff09e-7b75-7ea3-a1fe-d67b53c5fd53" data-app-action-sidebar-thread-title="Thread A"><span data-app-action-sidebar-thread-title="Thread A">Thread A</span></div>
    <div id="composer" data-above-composer-conversation-id="019ff09e-7b75-7ea3-a1fe-d67b53c5fd53"></div>
    <div id="stream" data-markdown-text-style="assistant-message">开始</div>
    <div class="_WorkspaceContent_test"><div class="rail"><div class="panel" data-summary-panel-variant><div>Native summary</div></div></div></div>
    <script>
      const sample = ${JSON.stringify({...sample, outputTokensPerSecond: 20})};
      window.fetch = async () => ({ok: true, json: async () => JSON.parse(JSON.stringify(sample))});
    </script>
    <script>${injection}</script>
    <script>${probe}</script>
  </body></html>`;
  const file = path.join(dir, 'live-speed.html');
  fs.writeFileSync(file, html);
  const result = spawnSync('C:/Program Files/Google/Chrome/Application/chrome.exe', [
    '--headless=new', '--disable-gpu', '--no-first-run',
    `--user-data-dir=${path.join(dir, 'profile')}`,
    '--virtual-time-budget=12000', '--window-size=900,900', '--dump-dom',
    'file:///' + file.replaceAll('\\', '/'),
  ], {maxBuffer: 32 * 1024 * 1024, encoding: 'utf8', timeout: 30000});
  assert.equal(result.status, 0, result.stderr?.slice(-1000));
  const match = result.stdout.match(/<pre id="results">([\s\S]*?)<\/pre>/);
  assert.ok(match, 'live-speed probe missing');
  const data = JSON.parse(match[1].replaceAll('&quot;', '"').replaceAll('&amp;', '&').replaceAll('&lt;', '<').replaceAll('&gt;', '>'));
  assert.ok(data.initialHidden, 'speed row must stay hidden while nothing is generated');
  assert.ok(data.live.length >= 3, `live estimate did not move: ${data.live.join(', ')}`);
  assert.ok(data.afterRebuild.every((value) => value.includes('≈')), `live estimate broke after a DOM rebuild: ${data.afterRebuild.join(', ')}`);
  assert.ok(data.hiddenAfter, 'speed row must disappear once output stops');
  console.log('Context panel live speed passed');
} finally {
  fs.rmSync(dir, {recursive: true, force: true, maxRetries: 5, retryDelay: 200});
}
