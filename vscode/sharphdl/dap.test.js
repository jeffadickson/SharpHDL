'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const http = require('node:http');
const Module = require('node:module');

class FakeEventEmitter {
  constructor() { this.listeners = []; }
  get event() { return fn => { this.listeners.push(fn); return { dispose: () => {
    this.listeners=this.listeners.filter(listener=>listener!==fn);
  } }; }; }
  fire(v) { for (const fn of this.listeners) fn(v); }
  dispose() { this.listeners.length = 0; }
}

function loadAdapterWithFakeVsCode() {
  const origLoad = Module._load;
  Module._load = function (request, parent, isMain) {
    if (request === 'vscode') {
      return {
        EventEmitter: FakeEventEmitter,
        commands: { registerCommand: () => ({ dispose: () => {} }) },
        languages: { createDiagnosticCollection: () => ({ dispose: () => {} }) },
        window: { createOutputChannel: () => ({ appendLine() {}, dispose() {} }), showInformationMessage() {}, showWarningMessage() {}, showErrorMessage() {} },
        debug: { registerDebugAdapterDescriptorFactory: () => ({ dispose: () => {} }) }
      };
    }
    return origLoad.apply(this, arguments);
  };
  try {
    delete require.cache[require.resolve('./extension.js')];
    return require('./extension.js');
  } finally {
    Module._load = origLoad;
  }
}

test('editor and DAP breakpoint operations reject invalid mutations and snapshot input', async () => {
  const {SharpHDLAdapter}=loadAdapterWithFakeVsCode();
  const conditions=[];
  const adapter=new SharpHDLAdapter(conditions);
  const replies=[];
  adapter.onDidSendMessage(message=>replies.push(message));
  const send=async(command,input)=>{
    await adapter.handleMessage({seq:replies.length+1,command,arguments:input});
    return replies.at(-1);
  };
  const add='sharphdl.addHardwareBreakpoint';
  const input={kind:'stage',index:255};
  assert.equal((await send(add,input)).body.count,1);
  input.index=256;
  assert.equal((await send(add,input)).success,false);
  assert.deepEqual(conditions,[{kind:'stage',index:255}]);
  assert.equal((await send('unsupported')).success,false);
  assert.equal((await send('sharphdl.clearHardwareBreakpoints')).body.count,0);
  adapter.dispose();
});

test('headless DAP exercises launch, Portable PDB source breakpoints, stackTrace, variables, evaluate, stepBack, and TinyRisc Hello World halt', async () => {
  let target = 'cil-pipeline';
  let cycle = 0;
  let halted = false;
  let uartText = '';
  const history = [];

  const server = http.createServer((req, res) => {
    let body = '';
    req.on('data', chunk => { body += chunk; });
    req.on('end', () => {
      const json = body ? JSON.parse(body) : {};
      const statePayload = () => target === 'cil-pipeline' ? {
        target,
        backend: 'interpreted',
        cycle,
        halted: false,
        stageOccupied: [cycle > 0, false],
        stageTokenIds: [cycle > 0 ? 1 : null, null],
        pendingTokens: cycle > 0 ? [1] : [],
        canStepBack: history.length > 0,
        registers: { output_data: String(cycle * 5) },
        watches: { output_valid: cycle > 1 ? '1' : '0' },
        graph: {
          nodes: [
            { id: 1, stage: 1, operation: 'Add', name: 'Cil_IL_000a', sourceFile: '/src/UnifiedDebugService.cs', sourceLine: 72, sourceColumn: 13 }
          ],
          edges: []
        }
      } : {
        target: 'tinyrisc',
        backend: 'interpreted',
        cycle,
        pc: halted ? '32' : String(cycle),
        instruction: halted ? '61440' : '33352',
        halted,
        fault: false,
        canStepBack: history.length > 0,
        uartBytes: uartText ? [...Buffer.from(uartText, 'ascii')] : [],
        uartText,
        memories: [{ name: 'scratch', depth: 256, width: 16 }],
        registers: { pc: halted ? '32' : String(cycle), r1: '258', halted: halted ? '1' : '0' },
        watches: { pc: halted ? '32' : String(cycle) }
      };

      res.setHeader('Content-Type', 'application/json');
      if (req.url === '/api/target' && req.method === 'POST') {
        target = json.target; cycle = 0; halted = false; uartText = ''; history.length = 0;
        res.end(JSON.stringify(statePayload()));
      } else if (req.url === '/api/state' && req.method === 'GET') {
        res.end(JSON.stringify(statePayload()));
      } else if (req.url === '/api/step' && req.method === 'POST') {
        history.push({ cycle, halted, uartText });
        cycle++;
        res.end(JSON.stringify({ state: statePayload(), transfer: { cycle: cycle - 1 } }));
      } else if (req.url === '/api/stepBack' && req.method === 'POST') {
        const prev = history.pop();
        cycle = prev.cycle; halted = prev.halted; uartText = prev.uartText;
        res.end(JSON.stringify({ state: statePayload() }));
      } else if (req.url.startsWith('/api/run') && req.method === 'POST') {
        cycle = 99; halted = true; uartText = 'Hello, world!\r\n';
        res.end(JSON.stringify({ state: statePayload(), stopReason: 'halted' }));
      } else if (req.url.startsWith('/api/memory') && req.method === 'GET') {
        res.end(JSON.stringify({ memory: 'scratch', depth: 256, width: 16, offset: 0, wordsHex: ['0x0048', '0x0065'] }));
      } else {
        res.statusCode = 404;
        res.end('Not found');
      }
    });
  });

  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();
  const baseUrl = `http://127.0.0.1:${port}`;

  try {
    const { SharpHDLAdapter } = loadAdapterWithFakeVsCode();
    // Run through the bridge with the production adapter and a loopback
    // simulator. The response listener must survive asynchronous HTTP I/O.
    const automation = new SharpHDLAdapter([]);
    try {
      const dispatch = require('./editorBridge').createDispatcher({workspace:{isTrusted:true}},automation);
      assert.equal((await dispatch('dap.launch',{arguments:{baseUrl}})).status,'Success');
      assert.equal((await dispatch('dap.threads',{})).body.threads[0].name,'Hardware clock');
      assert.equal((await dispatch('dap.stackTrace',{})).body.stackFrames.length,1);
      assert.equal((await dispatch('dap.disconnect',{})).status,'Success');
    } finally { automation.dispose(); }
    const { validateCondition } = require('./hardwareBreakpoints');
    const conds = [validateCondition({ kind: 'cycle', value: 3 })];
    const adapter = new SharpHDLAdapter(conds);
    const messages = [];
    adapter.onDidSendMessage(m => messages.push(m));

    let seq = 1;
    const send = async (command, args = {}) => {
      const mySeq = seq++;
      await adapter.handleMessage({ seq: mySeq, command, arguments: args });
      return messages.find(m => m.type === 'response' && m.request_seq === mySeq);
    };

    // 1. CIL pipeline target with Portable PDB breakpoints & step/rewind
    const initResp = await send('initialize');
    assert.equal(initResp.body.supportsStepBack, true);
    assert.equal(initResp.body.supportsEvaluateForHovers, true);

    const launchResp = await send('launch', { baseUrl, target: 'cil-pipeline' });
    assert.equal(launchResp.success, true);

    const bpResp = await send('setBreakpoints', {
      source: { path: '/src/UnifiedDebugService.cs' },
      breakpoints: [{ line: 72 }, { line: 999 }]
    });
    assert.equal(bpResp.body.breakpoints[0].verified, true);
    assert.equal(bpResp.body.breakpoints[1].verified, false);

    const stackResp = await send('stackTrace');
    assert.equal(stackResp.body.stackFrames[0].source.name, 'UnifiedDebugService.cs');
    assert.equal(stackResp.body.stackFrames[0].line, 72);

    const nextResp = await send('next');
    assert.equal(nextResp.success, true);
    assert.equal(adapter.state.cycle, 1);

    const backResp = await send('stepBack');
    assert.equal(backResp.success, true);
    assert.equal(adapter.state.cycle, 0);

    // Subscribe before continuing. A response acknowledges the request,
    // while only the stopped event signals the final observed hardware edge.
    const resume = (session, request) => new Promise((resolve,reject)=>{
      const finish = error => {
        clearTimeout(timer);
        subscription.dispose();
        if(error)reject(error);else resolve();
      };
      const subscription=session.onDidSendMessage(m=>{
        if(m.type==='event' && m.event==='stopped')finish();
      });
      const timer=setTimeout(()=>finish(new Error('Missing stopped event')),10000);
      request('continue').then(r=>{if(!r.success)finish(new Error(r.message));},finish);
    });
    await resume(adapter,send);
    assert.equal(adapter.state.cycle, 3);

    // 2. TinyRisc target with RAM/UART inspection and halt
    const adapter2 = new SharpHDLAdapter([]);
    const msgs2 = [];
    adapter2.onDidSendMessage(m => msgs2.push(m));
    let s2 = 1;
    const send2 = async (command, args = {}) => {
      const mySeq = s2++;
      await adapter2.handleMessage({ seq: mySeq, command, arguments: args });
      return msgs2.find(m => m.type === 'response' && m.request_seq === mySeq);
    };

    await send2('launch', { baseUrl, target: 'tinyrisc' });
    await resume(adapter2,send2);
    assert.equal(adapter2.state.halted, true);

    const uartEval = await send2('evaluate', { expression: 'uart' });
    assert.equal(uartEval.body.result, JSON.stringify('Hello, world!\r\n'));

    const ramEval = await send2('evaluate', { expression: 'ram[0]' });
    assert.equal(ramEval.body.result, '0x0048');

    const scopesResp = await send2('scopes');
    assert.equal(scopesResp.body.scopes.length, 4);
    const memVars = await send2('variables', { variablesReference: 3 });
    assert.equal(memVars.body.variables[0].name, 'scratch[0]');

    const badEval = await send2('evaluate', { expression: 'no_such_signal' });
    assert.equal(badEval.success, false);

    await send('disconnect');
    await send2('disconnect');
  } finally {
    server.close();
  }
});
