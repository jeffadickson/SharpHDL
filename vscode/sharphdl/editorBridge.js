'use strict';
const net=require('node:net');
const crypto=require('node:crypto');
const os=require('node:os');
const fs=require('node:fs');
const path=require('node:path');
const {groups}=require('./verificationManifest');

const editor=new Set('buildDesign runDesign verilatorLint verifyTinyRisc setupTools refreshVerification refreshProjects openVerificationFile jumpToMapped showMappedSignals openWaveforms generateProvenance addHardwareBreakpoint clearHardwareBreakpoints'.split(' '));
const dap=new Set('initialize launch configurationDone threads stackTrace scopes variables evaluate next stepIn stepOut stepBack continue pause setBreakpoints disconnect'.split(' '));

/** @typedef {{workspaceUri?:string,projectId?:string,file?:string,waveform?:string,arguments?:object}} EditorRequest */
/** Bind automation to the extension's actual handlers. Never forward arbitrary
 * command names or editor tree objects supplied by the client. */
function createDispatcher(vscode,adapter) {
  let seq=0;
  /** @param {string} id @param {EditorRequest} request */
  return async function dispatch(id,request,token) {
    const invalid=diagnostic=>({status:'InvalidInput',diagnostic});
    if(!vscode.workspace.isTrusted)return {status:'Unavailable',diagnostic:'Trusted workspace required.'};
    if(typeof id!=='string'||!request||typeof request!=='object'||Array.isArray(request))
      return invalid('Expected an operation and a request.');
    const name=id.slice(id.indexOf('.')+1);
    try {
      if(id==='dap.'+name && dap.has(name)) {
        const args=request.arguments??{};
        if(typeof args!=='object'||Array.isArray(args))return invalid('Expected DAP arguments.');
        if(name==='launch' && args.baseUrl!==undefined) {
          const url=new URL(args.baseUrl);
          if(url.protocol!=='http:'||!['localhost','127.0.0.1','[::1]'].includes(url.hostname))
            return invalid('Use a local simulator URL.');
        }
        const number=++seq;
        let reply;
        const listener=adapter.onDidSendMessage(m=>{
          if(m.type==='response'&&m.request_seq===number)reply=m;
        });
        try {
          await adapter.handleMessage({seq:number,command:name,arguments:args});
          return reply?.success?{status:'Success',body:reply.body}:
            {status:'Failed',diagnostic:reply?.message||'Missing DAP response.'};
        } finally {listener.dispose();}
      }
      if(id!=='editor.'+name||!editor.has(name))return invalid('Unknown editor operation.');
      let input;
      if(['buildDesign','runDesign','jumpToMapped','showMappedSignals','openWaveforms'].includes(name)){
        if(!request.workspaceUri||!request.projectId)return invalid('Supply workspaceUri and projectId.');
        input={workspaceUri:request.workspaceUri,projectId:request.projectId,waveform:request.waveform};
      } else if(name==='openVerificationFile'){
        const folder=vscode.workspace.workspaceFolders?.find(f=>f.uri.toString()===request.workspaceUri);
        if(!folder||!groups.some(g=>g.files.some(f=>f.path===request.file)))
          return invalid('Select a known verification artifact in an open workspace.');
        input=vscode.Uri.joinPath(folder.uri,...request.file.split('/'));
      } else if(name==='addHardwareBreakpoint'){
        if(!request.arguments)return invalid('Supply a breakpoint condition.');
        input=request.arguments;
      }
      const result=await vscode.commands.executeCommand('sharphdl.'+name,input,token);
      if(!result?.status)return {status:'Failed',diagnostic:'Missing command outcome.'};
      return {status:result.status,diagnostic:result.diagnostic,body:result};
    } catch(error) {return {status:'Failed',diagnostic:String(error.message||error)};}
  };
}

/** One bounded JSON request per connection. No open TCP port. */
async function listen(dispatch,makeToken) {
  const win=process.platform==='win32';
  const dir=win?null:fs.mkdtempSync(path.join(os.tmpdir(),'shdl-'));
  const endpoint=win?'shdl-'+crypto.randomUUID():path.join(dir,'editor.sock');
  const sockets=new Set();
  const server=net.createServer(socket=>{
    sockets.add(socket);
    const source=makeToken();
    socket.once('close',()=>{sockets.delete(socket);source.cancel();source.dispose();});
    socket.on('error',error=>console.error('SharpHDL editor pipe',error.message));
    let buffer='',sent=false;
    socket.setEncoding('utf8');
    socket.on('data',async chunk=>{
      if(sent)return;
      buffer+=chunk;
      if(Buffer.byteLength(buffer)>1048577){socket.destroy();return;}
      if(!buffer.includes('\n'))return;
      sent=true;
      let outcome;
      try {
        const {id,request}=JSON.parse(buffer);
        outcome=await dispatch(id,request,source.token);
      } catch(e){outcome={status:'InvalidInput',diagnostic:e.message};}
      if(!socket.destroyed)socket.end(JSON.stringify(outcome)+'\n');
    });
  });
  await new Promise((resolve,reject)=>{
    server.once('error',reject);
    server.listen(win?'\\\\.\\pipe\\'+endpoint:endpoint,resolve);
  });
  return {endpoint,dispose(){
    for(const socket of sockets)socket.destroy();
    server.close(()=>{if(dir)fs.rmdirSync(dir);});
  }};
}

/** Use VS Code's native provider on supported hosts. Activation on older
 * editors stays functional without an editor-connected stdio server. */
function registerBridge(vscode,context,makeAdapter) {
  if(!vscode.lm?.registerMcpServerDefinitionProvider)return;
  let pending;
  context.subscriptions.push(vscode.lm.registerMcpServerDefinitionProvider('sharphdl.editor',{
    async provideMcpServerDefinitions(){
      const dll=vscode.workspace.getConfiguration('sharphdl').get('mcpAssembly');
      if(!vscode.workspace.isTrusted||!dll||!path.isAbsolute(dll)||!fs.existsSync(dll))return [];
      if(!pending){
        const adapter=makeAdapter();
        context.subscriptions.push(adapter);
        pending=listen(createDispatcher(vscode,adapter),()=>new vscode.CancellationTokenSource());
      }
      const bridge=await pending;
      return [new vscode.McpStdioServerDefinition('SharpHDL','dotnet',[dll],{SHARPHDL_EDITOR_PIPE:bridge.endpoint})];
    }
  }),{dispose(){if(pending)pending.then(b=>b.dispose(),e=>console.error(e));}});
}
module.exports={listen,createDispatcher,registerBridge,editor,dap};
