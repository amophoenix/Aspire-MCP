#!/usr/bin/env node
// Fetch a few specific attachments to figure out what [Attachments][Attachment]<id>[/Attachment][/Attachments]
// references in WorkTicketVisitNotes actually points to.
const { spawn } = require('child_process');
const path = require('path');

const ids = process.argv.slice(2);
if (!ids.length) { console.error('usage: node probe-attachment.js <id> [id ...]'); process.exit(1); }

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
        let msg; try { msg = JSON.parse(line); } catch { continue; }
        if (msg.id != null && pending.has(msg.id)) {
            const { resolve } = pending.get(msg.id); pending.delete(msg.id); resolve(msg);
        }
    }
});
proc.stderr.on('data', () => {});
proc.on('exit', code => process.exit(code ?? 0));

let nextId = 1;
function call(method, params) {
    const id = nextId++;
    return new Promise(resolve => { pending.set(id, { resolve }); proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n'); });
}
function notify(method, params) { proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', method, params }) + '\n'); }

(async () => {
    await call('initialize', { protocolVersion: '2024-11-05', capabilities: {}, clientInfo: { name: 'probe', version: '0.1' } });
    notify('notifications/initialized');
    const filter = ids.map(i => `AttachmentID eq ${i}`).join(' or ');
    const res = await call('tools/call', { name: 'ListAttachment', arguments: { '$filter': filter, '$top': ids.length } });
    if (res.error) { console.error('ERR', JSON.stringify(res.error)); proc.kill(); return; }
    const outer = JSON.parse(res.result.content[0].text);
    let data = outer;
    if (data && typeof data.text === 'string') { try { data = JSON.parse(data.text); } catch {} }
    console.log(JSON.stringify(data, null, 2));
    proc.kill();
})().catch(e => { console.error('FATAL', e); proc.kill(); process.exit(1); });

setTimeout(() => { console.error('TIMEOUT'); proc.kill(); process.exit(2); }, 30000);
