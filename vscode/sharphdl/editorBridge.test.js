'use strict';
const test=require('node:test');
const assert=require('node:assert/strict');
const {spawn}=require('node:child_process');
const {createInterface}=require('node:readline');
const {createDispatcher,listen,editor,dap}=require('./editorBridge');

function fixture(){
  const calls=[];
  const host={workspace:{isTrusted:true},commands:{async executeCommand(id,input){
    calls.push(id);
    return {status:'Success',input};
  }}};
  const adapter={onDidSendMessage(fn){this.fn=fn;return {dispose(){}};},
    async handleMessage(req){
      this.fn({type:'response',request_seq:req.seq,success:true,body:{command:req.command}});
    }};
  return {host,calls,dispatch:createDispatcher(host,adapter)};
}
test('editor dispatch requires trust, known verbs and explicit selectors',async()=>{
  const {host,calls,dispatch}=fixture();
  for(const id of ['editor.unknown','editor.buildDesign','editor.openVerificationFile','editor.addHardwareBreakpoint','dap.unknown'])
    assert.equal((await dispatch(id,{})).status,'InvalidInput');
  assert.equal((await dispatch('dap.launch',{arguments:{baseUrl:'https://example.org'}})).status,'InvalidInput');
  assert.deepEqual(calls,[]);
  for(const name of dap)assert.equal((await dispatch('dap.'+name,{})).body.command,name);
  assert.equal((await dispatch('editor.buildDesign',{workspaceUri:'file:///repo',projectId:'demo'})).status,'Success');
  host.workspace.isTrusted=false;
  assert.equal((await dispatch('editor.setupTools',{})).status,'Unavailable');
  assert.deepEqual(calls,['sharphdl.buildDesign']);
});

test('provider requires trust and reuses one session across discovery calls',async()=>{
  const {host}=fixture();
  const context={subscriptions:[]};
  let provider,instances=0;
  host.lm={registerMcpServerDefinitionProvider(id,value){
    assert.equal(id,'sharphdl.editor');
    provider=value;
    return {dispose(){}};
  }};
  host.McpStdioServerDefinition=class {
    constructor(label,command,args,env){Object.assign(this,{label,command,args,env});}
  };
  let assembly='';
  host.workspace.getConfiguration=()=>({get:()=>assembly});
  require('./editorBridge').registerBridge(host,context,()=>{
    instances++;
    return {dispose(){}};
  });
  try {
    assert.deepEqual(await provider.provideMcpServerDefinitions(),[]);
    host.workspace.isTrusted=false;
    assembly=__filename;
    assert.deepEqual(await provider.provideMcpServerDefinitions(),[]);
    assert.equal(instances,0);
    host.workspace.isTrusted=true;
    const discover=async()=>(await provider.provideMcpServerDefinitions())[0];
    const [a,b]=await Promise.all([discover(),discover()]);
    assert.equal(instances,1);
    assert.equal(a.command,'dotnet');
    assert.deepEqual(a.args,[assembly]);
    assert.ok(a.env.SHARPHDL_EDITOR_PIPE);
    assert.equal(a.env.SHARPHDL_EDITOR_PIPE,b.env.SHARPHDL_EDITOR_PIPE);
  } finally {for(const resource of context.subscriptions)resource.dispose();}
});

// Set SHARPHDL_MCP_DLL to exercise the real server with a controlled host.
test('stdio MCP discovers and invokes live pipe operations',{skip:!process.env.SHARPHDL_MCP_DLL,timeout:90000},async t=>{
  const {dispatch,calls}=fixture();
  const bridge=await listen(dispatch,()=>({cancel(){},dispose(){}}));
  const server=spawn('dotnet',[process.env.SHARPHDL_MCP_DLL],{
    env:{...process.env,SHARPHDL_EDITOR_PIPE:bridge.endpoint},stdio:['pipe','pipe','ignore']});
  t.after(()=>{server.kill();bridge.dispose();});
  const lines=createInterface({input:server.stdout})[Symbol.asyncIterator]();
  let id=0;
  async function rpc(method,params){
    server.stdin.write(JSON.stringify({jsonrpc:'2.0',method,params,id:++id})+'\n');
    const reply=await lines.next();
    assert.ok(!reply.done,'Server stopped');
    const parsed=JSON.parse(reply.value);
    assert.equal(parsed.id,id);
    assert.ok(!parsed.error,JSON.stringify(parsed.error));
    return parsed.result;
  }
  await rpc('initialize',{protocolVersion:'2025-06-18',capabilities:{},clientInfo:{name:'bridge-test',version:'1'}});
  server.stdin.write(JSON.stringify({jsonrpc:'2.0',method:'notifications/initialized'})+'\n');
  const names=(await rpc('tools/list',{})).tools.map(tool=>tool.name);
  for(const [prefix,set] of [['editor',editor],['dap',dap]])
    for(const name of set)assert.ok(names.includes('sharphdl_'+prefix+'_'+name));
  const invoke=name=>rpc('tools/call',{name:'sharphdl_'+name,arguments:{request:{}}});
  assert.equal((await invoke('editor_buildDesign')).isError,true);
  assert.equal((await invoke('editor_refreshProjects')).structuredContent.status,'Success');
  assert.deepEqual(calls,['sharphdl.refreshProjects']);
  assert.equal((await invoke('dap_threads')).structuredContent.body.command,'threads');
});
