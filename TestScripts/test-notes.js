#!/usr/bin/env node
// Drive GetWorkTicketNotes. Usage examples:
//   node TestScripts/test-notes.js                            (last 30d default, prints CSV)
//   node TestScripts/test-notes.js --since=2026-04-01T00:00:00Z --out=notes.csv
//   node TestScripts/test-notes.js --workTicketId=106467
//
// `--out=path` writes the CSV to disk with a UTF-8 BOM so Excel on Windows
// detects the encoding and renders Spanish accents correctly. Other args
// (workTicketId, since, until, routeId) pass through to the tool.
const { spawn } = require('child_process');
const fs = require('fs');
const path = require('path');

const passthrough = ['workTicketId', 'since', 'until', 'routeId'];
const args = {};
let outPath = null;
for (const a of process.argv.slice(2)) {
    const m = a.match(/^--([^=]+)=(.*)$/);
    if (!m) continue;
    if (m[1] === 'out') outPath = m[2];
    else if (passthrough.includes(m[1])) args[m[1]] = m[2];
}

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
proc.stderr.on('data', () => {});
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
    await call('initialize', { protocolVersion: '2024-11-05', capabilities: {}, clientInfo: { name: 'test-notes', version: '0.1' } });
    notify('notifications/initialized');
    const res = await call('tools/call', { name: 'GetWorkTicketNotes', arguments: args });
    if (res.error) { console.error('ERR', JSON.stringify(res.error)); proc.kill(); return; }
    // content[0].text is the JSON-stringified {text: "<our composition's JSON>"}
    const outer = JSON.parse(res.result.content[0].text);
    const inner = JSON.parse(outer.text);
    console.error('filter   :', inner.filter);
    console.error('rowCount :', inner.rowCount);
    console.error('truncated:', inner.truncated);
    if (outPath) {
        // Prefix the UTF-8 BOM so Excel on Windows opens the file as UTF-8
        // instead of guessing Windows-1252 and mangling Spanish accents.
        fs.writeFileSync(outPath, '﻿' + inner.csv, 'utf8');
        console.error('wrote    :', path.resolve(outPath));
    } else {
        process.stdout.write(inner.csv);
    }
    proc.kill();
})().catch(e => { console.error('FATAL', e); proc.kill(); process.exit(1); });

setTimeout(() => { console.error('TIMEOUT'); proc.kill(); process.exit(2); }, 60000);
