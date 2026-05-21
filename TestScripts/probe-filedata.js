#!/usr/bin/env node
const { spawn } = require('child_process');
const path = require('path');
const dll = path.resolve(__dirname, '..', 'AspireAPI', 'bin', 'Debug', 'net8.0', 'AspireAPI.dll');
const proc = spawn('dotnet', [dll], { stdio: ['pipe', 'pipe', 'pipe'] });
let buffer = '';
const pending = new Map();
proc.stdout.on('data', chunk => {
    buffer += chunk.toString('utf8');
    let idx;
    while ((idx = buffer.indexOf('\n')) !== -1) {
        const line = buffer.slice(0, idx).trim(); buffer = buffer.slice(idx + 1);
        if (!line) continue;
        let msg; try { msg = JSON.parse(line); } catch { continue; }
        if (msg.id != null && pending.has(msg.id)) { const { resolve } = pending.get(msg.id); pending.delete(msg.id); resolve(msg); }
    }
});
proc.stderr.on('data', () => {});
proc.on('exit', code => process.exit(code ?? 0));
let nextId = 1;
function call(method, params) { const id = nextId++; return new Promise(resolve => { pending.set(id, { resolve }); proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n'); }); }
function notify(method, params) { proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', method, params }) + '\n'); }
(async () => {
    await call('initialize', { protocolVersion: '2024-11-05', capabilities: {}, clientInfo: { name: 'p', version: '0.1' } });
    notify('notifications/initialized');
    for (const args of [
        { 'AttachmentID': '51040' },
        { 'attachmentID': '51040' },
        { 'attachmentId': '51040' },
        { 'id': '51040' },
    ]) {
        const res = await call('tools/call', { name: 'GetAttachmentsAttachmentFileData', arguments: args });
        const text = res.result.content[0].text;
        let outer; try { outer = JSON.parse(text); } catch { outer = text; }
        let inner = outer; if (outer && typeof outer.text === 'string') { try { inner = JSON.parse(outer.text); } catch {} }
        console.log('args =', JSON.stringify(args));
        const out = typeof inner === 'string' ? inner : JSON.stringify(inner, null, 2);
        console.log(out.slice(0, 800));
        console.log();
    }
    proc.kill();
})().catch(e => { console.error('FATAL', e); proc.kill(); process.exit(1); });
setTimeout(() => { console.error('TIMEOUT'); proc.kill(); process.exit(2); }, 30000);
