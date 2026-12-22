#!/usr/bin/env node
// A stand-in for `pi --mode rpc` used by the tests: answers a few commands and streams a canned run.
let buf = '';
const out = (o) => process.stdout.write(JSON.stringify(o) + '\n');
process.stdin.setEncoding('utf8');
process.stdin.on('data', (d) => {
  buf += d;
  let i;
  while ((i = buf.indexOf('\n')) >= 0) {
    const line = buf.slice(0, i);
    buf = buf.slice(i + 1);
    const cmd = JSON.parse(line);
    const reply = (data) => out({ id: cmd.id, type: 'response', command: cmd.type, success: true, data });
    switch (cmd.type) {
      case 'get_state':
        reply({ model: { id: 'm1', provider: 'p' }, thinkingLevel: 'off', isStreaming: false, sessionId: 's1' });
        break;
      case 'prompt':
        reply({ disposition: 'started' });
        out({ type: 'agent_start' });
        // A string containing U+2028, which must not split the record.
        out({ type: 'message_update', assistantMessageEvent: { type: 'text_delta', contentIndex: 0, delta: `echo:${cmd.message} end` } });
        out({ type: 'agent_settled' });
        break;
      case 'fail':
        out({ id: cmd.id, type: 'response', command: 'fail', success: false, error: 'nope' });
        break;
      case 'die':
        process.exit(3);
    }
  }
});
process.stdin.on('end', () => process.exit(0));
