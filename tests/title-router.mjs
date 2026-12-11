// node tests/title-router.mjs <built-dll> [current-main-bundle]
import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import vm from 'node:vm';
import {fileURLToPath} from 'node:url';

const modern = 'async function B(e,t,n){let a=n.ready,v=null,T=a.then(async function({conversationId:e,cwd:n}){let[r,a]=await Promise.all([t.getCachedConversationMetadata(e),t.getHostId()]);if(!r)return null;let s={hostId:a,cwd:n,preferToolFree:"openai"===r.modelProvider,serviceName:r.serviceName??void 0};return{conversationId:e,request:s}});return(async function(){let n=v??await T;if(!n)return null;let r=Promise.resolve("preview"),i=[],a=e=>e;return M.appServices.threadMetadataGeneration?.generateTitle({...n.request,readOnlyAppToolAllowlist:i,prompt:r?()=>r.then(a):a(null)})})()}';
const automation = 'let n=ez.appServices.threadMetadataGeneration?.generateTitle({hostId:eK.fI,preferToolFree:!0,prompt:(0,eN.f)(e),cwd:null,readOnlyAppToolAllowlist:[]})';
const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cdu-title-router-'));
try {
  const fixture = path.join(dir, 'fixtures.json');
  const sources = [modern, automation];
  if (process.argv[3]) sources.push(fs.readFileSync(process.argv[3], 'utf8'));
  fs.writeFileSync(fixture, JSON.stringify(sources));
  const patch = () => JSON.parse(execFileSync('pwsh', ['-NoProfile', '-File', fileURLToPath(new URL('./config-client-patch.ps1', import.meta.url)), '-AssemblyPath', path.resolve(process.argv[2]), '-FixturePath', fixture], {encoding:'utf8',maxBuffer:32*1024*1024,timeout:30000}));
  const patched = patch();
  assert.equal(patched[0].split('__CODEX_TITLE_ROUTER__').length - 1, 1);
  assert.equal(patched[1], automation, 'automation titles remain native');
  fs.writeFileSync(fixture, JSON.stringify([patched[0]]));
  assert.equal(patch()[0], patched[0], 'title patch is idempotent');
  if (patched[2]) {
    assert.equal(patched[2].split('__CODEX_TITLE_ROUTER__').length - 1, 1);
    const file = path.join(dir, 'current.mjs'); fs.writeFileSync(file, patched[2]);
    execFileSync(process.execPath, ['--check', file]);
  }

  const injection = fs.readFileSync(new URL('../injection.js', import.meta.url), 'utf8');
  const start = injection.indexOf('globalThis.__CODEX_TITLE_ROUTER__ = {');
  const end = injection.indexOf('  readTitleSettings(true)', start);
  assert.ok(start >= 0 && end > start);
  const payloads = [], nativeCalls = [];
  const metadata = {latestModel:'model-A', modelProvider:'provider-A', serviceName:'service-A'};
  const service = {async generateTitle(args) {assert.equal(this, service);nativeCalls.push(args);return {title:'native'};}};
  const box = {version:'fixture',titleSettings:{mode:'current',available:true},requestTitle:async p => (payloads.push(p), {title:'custom'}),M:{appServices:{threadMetadataGeneration:service}}};
  vm.createContext(box);
  vm.runInContext(injection.slice(start, end) + '\n' + patched[0], box);
  const router = box.__CODEX_TITLE_ROUTER__;
  for (const prompt of ['plain', ()=>'lazy', ()=>Promise.resolve('async lazy')]) {
    await router.title(metadata, {prompt});
  }
  assert.deepEqual(payloads.map(p=>p.prompt), ['plain','lazy','async lazy']);
  assert.ok(payloads.every(p=>p.model==='model-A' && p.provider==='provider-A'));

  let loads = 0, resolutions = 0;
  const getMetadata = async () => (loads++, metadata);
  const args = {prompt:()=> (resolutions++, Promise.resolve('preview'))};
  for (const settings of [null, {mode:'off'}, {mode:'current',available:false}]) {
    box.titleSettings = settings;
    assert.equal(router.title(getMetadata, args), undefined, 'native fallback must be synchronous');
  }
  assert.equal(loads, 0);
  assert.equal(resolutions, 0);

  const manager = {async getCachedConversationMetadata(id){assert.equal(id,'thread');return metadata;},async getHostId(){return 'local';}};
  const input = {ready:Promise.resolve({conversationId:'thread',cwd:'D:/fixture'})};
  box.titleSettings = {mode:'current',available:true};
  assert.equal((await box.B(null, manager, input)).title, 'custom');
  assert.equal(payloads.at(-1).prompt, 'preview');
  assert.equal(payloads.at(-1).model, metadata.latestModel);
  assert.equal(nativeCalls.length, 0);

  box.titleSettings = {mode:'off'};
  assert.equal((await box.B(null, manager, input)).title, 'native');
  const nativeArgs = nativeCalls[0];
  assert.equal(nativeArgs.hostId, 'local');
  assert.equal(nativeArgs.cwd, 'D:/fixture');
  assert.equal(nativeArgs.serviceName, metadata.serviceName);
  assert.equal(nativeArgs.preferToolFree, false);
  assert.equal(nativeArgs.readOnlyAppToolAllowlist.length, 0);
  assert.equal(await nativeArgs.prompt(), 'preview');

  box.titleSettings = {mode:'current',available:true};
  const route = (conversation, value) => router.title(conversation, value) ?? service.generateTitle(value);
  assert.equal(await route(async()=>null, args), null);
  assert.equal(await route(metadata, {prompt:()=>'   '}), null);
  box.requestTitle = async () => {throw Error('helper failed');};
  await assert.rejects(route(metadata, {prompt:'x'}), /helper failed/);
  assert.equal(nativeCalls.length, 1, 'failed custom requests must not trigger a second provider request');
  console.log('Title router passed: current call, legacy contract, lazy prompt, metadata, synchronous native fallback, cancellation, failure, idempotency.');
} finally {
  fs.rmSync(dir, {recursive:true,force:true});
}
