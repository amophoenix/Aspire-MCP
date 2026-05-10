#!/usr/bin/env node
// One-off probe: shows the field shape returned by /WorkTicketVisitNotes.
// Usage: node TestScripts/probe-visit-notes.js [top]
const { spawn } = require('child_process');
const path = require('path');

const top = Number(process.argv[2] || 3);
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
proc.stderr.on('data', () => {}); // suppress framework logs
proc.on('exit', code => process.exit(code ?? 0));

let nextId = 1;
function call(method, params) {
    const id = nextId++;
    return new Promise(resolve => {
        pending.set(id, { resolve });
        proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
    });
}
function notify(method, params) {
    proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', method, params }) + '\n');
}

(async () => {
    await call('initialize', { protocolVersion: '2024-11-05', capabilities: {}, clientInfo: { name: 'probe', version: '0.1' } });
    notify('notifications/initialized');

    const res = await call('tools/call', {
        name: 'ListWorkTicketVisitNote',
        arguments: { '$top': top, '$orderby': 'WorkTicketVisitNoteID desc' }
    });
    if (res.error) {
        console.error('TOOL ERROR', JSON.stringify(res.error));
        proc.kill();
        return;
    }
    const text = res.result.content[0].text;
    let payload;
    try { payload = JSON.parse(text); } catch { payload = text; }
    // payload likely shaped as { text: "<json string from API>" } per the wrap-in-text adapter
    let data = payload;
    if (data && typeof data === 'object' && typeof data.text === 'string') {
        try { data = JSON.parse(data.text); } catch {}
    }
    console.log('--- raw shape ---');
    console.log(JSON.stringify(data, null, 2).slice(0, 4000));
    if (Array.isArray(data?.value) && data.value.length) {
        console.log('--- field names on first row ---');
        console.log(Object.keys(data.value[0]).join(', '));
    } else if (Array.isArray(data) && data.length) {
        console.log('--- field names on first row ---');
        console.log(Object.keys(data[0]).join(', '));
    }
    proc.kill();
})().catch(e => { console.error('FATAL', e); proc.kill(); process.exit(1); });

setTimeout(() => { console.error('TIMEOUT'); proc.kill(); process.exit(2); }, 30000);
