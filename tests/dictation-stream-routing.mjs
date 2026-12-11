// node tests/dictation-stream-routing.mjs <built-dll>
import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import vm from 'node:vm';
import {fileURLToPath} from 'node:url';

const composer = 'function start(){let r=tn?(0,g._s)(ta,W,J)??ta.get(g.F,null!=x.chatgpt):e8;null!=ee.timings&&(ee.timings.streamingAttempted=r);if(r)return j.prepareStreaming("composer");return "buffered";}';
const unrelated = 'function other(){let r=tn?(0,g._s)(ta,W,J)??ta.get(g.F,null!=x.chatgpt):e8;return r;}';
const connect = 'async function connect(){return(await p._n.getInstance().post("/codex/dictation-stream-connect-info",void 0)).body}';
const endpoint = 'function endpoint(t){let r=new URL(t);return this.options.useTranscriptionServer&&(r.pathname=new URL("v2/stream",r).pathname),r.toString()}';
const native = 'const a={appServices:{dictationStreaming:{native:true}}};let l=a.appServices?.dictationStreaming;globalThis.transport=l;';
const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cdu-stream-routing-'));
try {
  const fixture = path.join(dir, 'fixtures.json');
  fs.writeFileSync(fixture, JSON.stringify([composer, unrelated, connect, endpoint, native]));
  const patched = JSON.parse(execFileSync('pwsh', ['-NoProfile', '-File', fileURLToPath(new URL('./config-client-patch.ps1', import.meta.url)), '-AssemblyPath', path.resolve(process.argv[2]), '-FixturePath', fixture], {encoding:'utf8',timeout:30000}));
  assert.equal(patched[1], unrelated, 'unrelated rollout remains unchanged');
  const helper = {websocketUrl:'ws://127.0.0.1:12345/dictation',protocols:['test']};
  const calls = [];
  const ctx = {URL,ee:{timings:{}},j:{prepareStreaming(surface){calls.push(surface);return 'streaming';}},__CODEX_DICTATION_CONNECT_INFO__:helper};
  vm.createContext(ctx);
  vm.runInContext([patched[0],...patched.slice(2)].join('\n'), ctx);
  assert.equal(ctx.start(), 'streaming');
  assert.deepEqual(calls, ['composer']);
  assert.equal(ctx.ee.timings.streamingAttempted, true);
  assert.equal(ctx.transport, null);
  assert.equal(await ctx.connect(), helper, 'connect-info never reaches the official client');
  assert.equal(ctx.endpoint.call({options:{useTranscriptionServer:true}}, helper.websocketUrl), helper.websocketUrl, 'native v2 rollout preserves the helper route');
  delete ctx.__CODEX_DICTATION_CONNECT_INFO__;
  assert.equal(ctx.endpoint.call({options:{useTranscriptionServer:true}}, 'wss://example.test/dictation/stream'), 'wss://example.test/dictation/v2/stream', 'official routing remains available without the helper');
  console.log('Dictation routing passed: streaming selection, helper connect-info, native transport bypass, v2 route, unrelated rollout.');
} finally {
  fs.rmSync(dir, {recursive:true,force:true});
}
