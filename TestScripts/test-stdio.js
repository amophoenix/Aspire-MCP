#!/usr/bin/env node
// Minimal stdio MCP smoke test: initialize, list tools, call GetVersionGetApiVersion.
// Expects to be run from the project root: `node TestScripts/test-stdio.js`.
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
        const line = buffer.slice(0, idx).trim();
        buffer = buffer.slice(idx + 1);
        if (!line) continue;
        let msg;
        try { msg = JSON.parse(line); } catch { continue; }
        if (msg.id != null && pending.has(msg.id)) {
            const { resolve } = pending.get(msg.id);
            pending.delete(msg.id);
            resolve(msg);
        }
    }
});

proc.stderr.on('data', d => process.stderr.write(d));
proc.on('exit', code => process.exit(code ?? 0));

let nextId = 1;
function call(method, params) {
    const id = nextId++;
    const req = { jsonrpc: '2.0', id, method, params };
    return new Promise(resolve => {
        pending.set(id, { resolve });
        proc.stdin.write(JSON.stringify(req) + '\n');
    });
}
function notify(method, params) {
    const req = { jsonrpc: '2.0', method, params };
    proc.stdin.write(JSON.stringify(req) + '\n');
}

(async () => {
    const init = await call('initialize', { protocolVersion: '2024-11-05', capabilities: {}, clientInfo: { name: 'verify', version: '0.1' } });
    console.log('initialize ->', init.result?.serverInfo);
    notify('notifications/initialized');
    const list = await call('tools/list');
    console.log('tools/list count ->', list.result?.tools?.length);
    console.log('tool names ->', list.result?.tools?.map(t => t.name).join(', '));
    const ver = await call('tools/call', { name: 'GetVersionGetApiVersion', arguments: {} });
    console.log('GetVersionGetApiVersion ->', JSON.stringify(ver.result || ver.error).slice(0, 400));
    proc.kill();
})().catch(e => { console.error('FATAL', e); proc.kill(); process.exit(1); });

setTimeout(() => { console.error('TIMEOUT'); proc.kill(); process.exit(2); }, 30000);
