// node tests/context-panel-reasoning-speed.mjs
// Reasoning text is not rendered while the model thinks. The panel must still
// move by reading the live turn model, and settle on the measured value later.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {spawnSync} from 'node:child_process';

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cdu-reasoning-speed-'));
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
      const turn = window.__fakeTurn;
      const reasoning = turn.items[0];
      const seen = [];
      for (let i = 0; i < 12; i += 1) {
        reasoning.content += '模型正在推理的隐藏文本内容，不会显示在界面上。'.repeat(1 + (i % 3));
        turn.items[0] = {...reasoning};
        window.__codexRoot._internalRoot.current.memoizedProps.turn = {...turn, items: [...turn.items]};
        await wait(120);
        seen.push(speed());
      }
      const live = [...new Set(seen.filter((value) => value.includes('≈')))];
      const answerChars = document.querySelector('#stream')?.textContent.length;
      const mounted = !!document.querySelector('#codex-context-panel .ccp-speed-val');
      // The turn is still running: a quiet stretch must not hide the row.
      await wait(2500);
      const visibleWhileActive = shown();
      const done = {...window.__codexRoot._internalRoot.current.memoizedProps.turn, status: 'complete'};
      window.__codexRoot._internalRoot.current.memoizedProps.turn = done;
      await wait(2000);
      const hiddenAfter = !shown();
      const pre = document.createElement('pre');
      pre.id = 'results';
      pre.textContent = JSON.stringify({live, answerChars, visibleWhileActive, hiddenAfter, mounted, seen});
      document.body.append(pre);
    }, 1200);
  `;
  const html = `<!doctype html><html lang="en" style="color-scheme:dark"><head><meta charset="utf-8"><style>
    body{margin:0;background:#0a0a0a;color:#fff;font:14px "Segoe UI",sans-serif}
    #stream{width:520px;min-height:24px}
    .rail{width:320px;padding:16px}
    pre{display:none}
  </style></head><body>
    <div data-app-action-sidebar-thread-selected="true" data-app-action-sidebar-thread-id="local:019ff09e-7b75-7ea3-a1fe-d67b53c5fd53" data-app-action-sidebar-thread-title="Thread A"><span data-app-action-sidebar-thread-title="Thread A">Thread A</span></div>
    <div id="composer" data-above-composer-conversation-id="019ff09e-7b75-7ea3-a1fe-d67b53c5fd53"></div>
    <div id="stream" data-markdown-text-style="assistant-message">上一条已经完成的回复，用来确认工具栏文字没有变化。</div>
    <div class="_WorkspaceContent_test"><div class="rail"><div class="panel" data-summary-panel-variant><div>Native summary</div></div></div></div>
    <script>
      const sample = ${JSON.stringify({...sample, outputTokensPerSecond: null})};
      window.fetch = async () => ({ok: true, json: async () => JSON.parse(JSON.stringify(sample))});
      window.__fakeTurn = {
        status: 'in_progress',
        items: [{type: 'reasoning', content: '先读一遍当前状态。'}],
      };
      window.__codexRoot = {_internalRoot: {current: {memoizedProps: {turnId: 'turn-1', turn: window.__fakeTurn}, sibling: null, child: null, return: null}}};
    </script>
    <script>${injection}</script>
    <script>${probe}</script>
  </body></html>`;
  const file = path.join(dir, 'reasoning-speed.html');
  fs.writeFileSync(file, html);
  const result = spawnSync('C:/Program Files/Google/Chrome/Application/chrome.exe', [
    '--headless=new', '--disable-gpu', '--no-first-run',
    `--user-data-dir=${path.join(dir, 'profile')}`,
    '--virtual-time-budget=12000', '--window-size=900,900', '--dump-dom',
    'file:///' + file.replaceAll('\\', '/'),
  ], {maxBuffer: 32 * 1024 * 1024, encoding: 'utf8', timeout: 30000});
  assert.equal(result.status, 0, result.stderr?.slice(-1000));
  const match = result.stdout.match(/<pre id="results">([\s\S]*?)<\/pre>/);
  assert.ok(match, 'reasoning-speed probe missing');
  const data = JSON.parse(match[1].replaceAll('&quot;', '"').replaceAll('&amp;', '&').replaceAll('&lt;', '<').replaceAll('&gt;', '>'));
  assert.ok(data.live.length >= 2, `reasoning did not move the estimate: ${data.live.join(', ')}`);
  assert.ok(data.answerChars < 60, 'the visible answer must stay unchanged during the reasoning phase');
  assert.ok(data.visibleWhileActive, 'speed row must stay visible while the turn is still running');
  assert.ok(data.hiddenAfter, 'speed row must disappear once the turn ends');
  console.log('Context panel reasoning speed passed');
} finally {
  fs.rmSync(dir, {recursive: true, force: true, maxRetries: 5, retryDelay: 200});
}
