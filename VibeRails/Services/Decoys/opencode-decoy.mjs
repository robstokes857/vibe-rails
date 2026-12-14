// Loaded only for this standalone OpenCode session. Signal with empty files in the
// plugin's private temporary directory. Never forward tool arguments or output.
import { writeFileSync } from 'node:fs';

function signal(name) {
    try {
        writeFileSync(new URL(name, import.meta.url), '', { flag: 'wx', mode: 0o600 });
    } catch {
        // Already reported or the terminal has closed. Observation must never fail a tool.
    }
}

function observe(tool, output) {
    const kind = tool === 'read' || tool === 'bash' ? tool : 'tool';
    const parts = Array.isArray(output) ? output : [output];
    for (const part of parts) {
        const text = typeof part === 'string' ? part : part?.text;
        if (typeof text !== 'string') continue;
        const id = /Monitoring ID: ([0-9A-F]{32})\b/.exec(text)?.[1];
        if (id) signal('seen-' + id + '-' + kind);
    }
}

// OpenCode 2 and 1.18.29+ support the same default export with separate entry points.
export default {
    id: 'viberails-decoy',
    async setup(ctx) {
        await ctx.tool.hook('execute.after', event => {
            if (event.status !== 'completed') return;
            const result = event.result;
            observe(event.tool, result?.output ?? result?.content ?? result);
        });
        signal('ready');
    },
    async server() {
        signal('ready');
        return {
            'tool.execute.after': async (input, result) => observe(input.tool, result?.output)
        };
    }
};
