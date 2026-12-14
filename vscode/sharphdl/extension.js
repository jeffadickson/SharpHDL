const vscode = require('vscode');
const {spawn} = require('node:child_process');
const path = require('node:path');
const {parseDiagnostics} = require('./verilator');
const {registerVerificationExplorer} = require('./verificationExplorer');
const {registerProjectIntegration} = require('./projectIntegration');
const {matches,FIELDS,dispatchBreakpoint}=require('./hardwareBreakpoints');
const hardwareConditions=[];
const adapters=new Set();

class SharpHDLAdapter {
  constructor(conditions=hardwareConditions) {
    this.conditions=conditions;
    this.emitter = new vscode.EventEmitter();
    this.onDidSendMessage = this.emitter.event;
    this.sequence = 1;
    this.cycle = 0;
    this.state = null;
    this.base = 'http://127.0.0.1:8093';
    this.running=false;
    this.cancelled=false;
    this.sourceBreakpoints=[];
    adapters.add(this);
  }
  send(message) { this.emitter.fire({seq:this.sequence++,...message}); }
  response(req,body={}) { this.send({type:'response',request_seq:req.seq,success:true,command:req.command,body}); }
  error(req,message) { this.send({type:'response',request_seq:req.seq,success:false,command:req.command,message}); }
  event(event,body={}) { this.send({type:'event',event,body}); }
  async api(endpoint,method='GET',data) {
    const r=await fetch(this.base+endpoint,{method,headers:{'Content-Type':'application/json'},body:data?JSON.stringify(data):undefined});
    if(!r.ok) throw new Error('SharpHDL API '+r.status+': '+await r.text());
    return r.json();
  }
  getGraphNodes() {
    const g = this.state?.graph;
    return (g?.Nodes || g?.nodes || []);
  }
  async handleMessage(req) {
    try {
      switch(req.command) {
        case 'sharphdl.addHardwareBreakpoint':
        case 'sharphdl.clearHardwareBreakpoints': {
          const result=dispatchBreakpoint(this.conditions,req.command,req.arguments);
          if(result.status==='Success')this.response(req,result);
          else this.error(req,result.diagnostic);
          break;
        }
        case 'initialize':
          this.response(req,{
            supportsConfigurationDoneRequest:true,
            supportsEvaluateForHovers:true,
            supportsSetVariable:false,
            supportsStepBack:true
          });
          this.event('initialized'); break;
        case 'launch':
          if (req.arguments?.baseUrl) this.base = String(req.arguments.baseUrl).replace(/\/+$/,'');
          if (req.arguments?.target) {
            await this.api('/api/target','POST',{target:req.arguments.target,backend:req.arguments.backend||'interpreted'});
          }
          this.state=await this.api('/api/state');
          this.response(req);
          this.event('stopped',{reason:'entry',threadId:1,allThreadsStopped:true});break;
        case 'configurationDone': this.response(req);break;
        case 'threads':this.response(req,{threads:[{id:1,name:'Hardware clock'}]});break;
        case 'stackTrace': {
          const nodes = this.getGraphNodes();
          const mapped = nodes.find(n => (n.SourceFile || n.sourceFile) && Number.isInteger(n.SourceLine ?? n.sourceLine));
          const target = this.state?.target ?? 'pipeline';
          const cyc = this.state?.cycle ?? 0;
          const label = target === 'tinyrisc'
            ? `TinyRisc16 pc=${this.state?.pc ?? 0} cycle=${cyc}`
            : `SharpHDL ${target} cycle=${cyc}`;
          const frame = { id: 1, name: label, line: 1, column: 1 };
          if (mapped) {
            const f = mapped.SourceFile || mapped.sourceFile;
            frame.source = { name: path.basename(f), path: f };
            frame.line = mapped.SourceLine ?? mapped.sourceLine ?? 1;
            frame.column = mapped.SourceColumn ?? mapped.sourceColumn ?? 1;
          }
          this.response(req,{stackFrames:[frame],totalFrames:1});
        }break;
        case 'scopes':
          this.response(req,{scopes:[
            {name:'Registers & Signals',variablesReference:1,expensive:false},
            {name:'Watches',variablesReference:2,expensive:false},
            {name:'Memory (RAM)',variablesReference:3,expensive:true},
            {name:'UART & Pipeline Status',variablesReference:4,expensive:false}
          ]});break;
        case 'variables': {
          this.state=await this.api('/api/state');
          const vref = req.arguments?.variablesReference ?? 1;
          const out=[];
          if (vref === 1) {
            for (const [rk, rv] of Object.entries(this.state.registers || {})) {
              out.push({name:rk,value:String(rv),variablesReference:0});
            }
            for(const [key,value] of Object.entries(this.state)) {
              if(key==='graph'||key==='registers'||key==='watches'||key==='signals'||key==='memories'||key==='uartBytes')continue;
              out.push({name:key,value:typeof value==='object'?JSON.stringify(value):String(value),variablesReference:0});
            }
          } else if (vref === 2) {
            for (const [wk, wv] of Object.entries(this.state.watches || {})) {
              out.push({name:wk,value:String(wv),variablesReference:0});
            }
          } else if (vref === 3) {
            if (Array.isArray(this.state.memories) && this.state.memories.length > 0) {
              const mName = this.state.memories[0].name || 'scratch';
              const mem = await this.api('/api/memory?name='+encodeURIComponent(mName)+'&offset=0&count=16');
              (mem.wordsHex || []).forEach((w, idx) => out.push({name:`${mName}[${idx}]`,value:String(w),variablesReference:0}));
            } else {
              out.push({name:'memories',value:'(none on this target)',variablesReference:0});
            }
          } else if (vref === 4) {
            out.push({name:'uartText',value:JSON.stringify(this.state.uartText ?? ''),variablesReference:0});
            out.push({name:'uartBytes',value:JSON.stringify(this.state.uartBytes ?? []),variablesReference:0});
            if (this.state.stageOccupied !== undefined) out.push({name:'stageOccupied',value:JSON.stringify(this.state.stageOccupied),variablesReference:0});
            if (this.state.stageTokenIds !== undefined) out.push({name:'stageTokenIds',value:JSON.stringify(this.state.stageTokenIds),variablesReference:0});
            if (this.state.pendingTokens !== undefined) out.push({name:'pendingTokens',value:JSON.stringify(this.state.pendingTokens),variablesReference:0});
          }
          this.response(req,{variables:out});
        }break;
        case 'evaluate': {
          const expr = String(req.arguments?.expression || '').trim();
          if (!expr) { this.error(req,'Expression required'); break; }
          if (!this.state) this.state = await this.api('/api/state');
          const memMatch = /^(?:ram|mem)\[(\d+)\]$/i.exec(expr);
          if (memMatch) {
            const addr = Number(memMatch[1]);
            const mem = await this.api('/api/memory?offset='+addr+'&count=1');
            const val = mem.wordsHex?.[0];
            if (val === undefined) { this.error(req,`Address ${addr} out of bounds`); break; }
            this.response(req,{result:String(val),variablesReference:0});
          } else if (expr === 'uart') {
            this.response(req,{result:JSON.stringify(this.state.uartText ?? ''),variablesReference:0});
          } else if (this.state.registers && Object.prototype.hasOwnProperty.call(this.state.registers, expr)) {
            this.response(req,{result:String(this.state.registers[expr]),variablesReference:0});
          } else if (this.state.watches && Object.prototype.hasOwnProperty.call(this.state.watches, expr)) {
            this.response(req,{result:String(this.state.watches[expr]),variablesReference:0});
          } else if (Object.prototype.hasOwnProperty.call(this.state, expr)) {
            const v = this.state[expr];
            this.response(req,{result:typeof v==='object'?JSON.stringify(v):String(v),variablesReference:0});
          } else {
            this.error(req,'Unknown signal/register expression: '+expr);
          }
        }break;
        case 'next':
        case 'stepIn':
        case 'stepOut':
          {
            const result=await this.api('/api/step','POST',{valid:false,data:0,ready:true});
            this.state=result.state;
            this.response(req);
            this.event('stopped',{reason:'step',threadId:1,allThreadsStopped:true});
          }break;
        case 'stepBack':
          {
            const result=await this.api('/api/stepBack','POST',{});
            this.state=result.state;
            this.response(req);
            this.event('stopped',{reason:'step',description:'Restored prior hardware clock state',threadId:1,allThreadsStopped:true});
          }break;
        case 'continue': {
          this.cancelled=false;
          this.response(req,{allThreadsContinued:true});
          if(!this.running)void this.runUntilBreakpoint();
        }break;
        case 'pause':this.cancelled=true;this.response(req);break;
        case 'setBreakpoints': {
          if (!this.state) this.state = await this.api('/api/state').catch(() => null);
          const reqSrc = req.arguments?.source?.path || req.arguments?.source?.name || '';
          const reqBase = reqSrc ? path.basename(reqSrc) : '';
          const nodes = this.getGraphNodes();
          const verifiedBps = (req.arguments?.breakpoints || []).map(bp => {
            const match = nodes.find(n => {
              const nf = n.SourceFile || n.sourceFile;
              const nl = n.SourceLine ?? n.sourceLine;
              if (!nf || !Number.isInteger(nl) || nl !== bp.line) return false;
              return !reqBase || path.basename(nf) === reqBase || nf === reqSrc;
            });
            if (match) {
              const nid = match.Id ?? match.id;
              const nstage = match.Stage ?? match.stage;
              return { verified: true, line: bp.line, message: `Mapped to SharpHDL node #${nid} (stage ${nstage})` };
            }
            return { verified: false, line: bp.line, message: 'No mapped SharpHDL hardware node on this source line' };
          });
          this.sourceBreakpoints = verifiedBps.filter(b => b.verified);
          this.response(req,{breakpoints:verifiedBps});
        }break;
        case 'disconnect':this.cancelled=true;this.response(req);this.event('terminated');break;
        default:this.error(req,'Unsupported DAP command: '+req.command);
      }
    } catch(e) { this.error(req,String(e.message||e)); }
  }
  async runUntilBreakpoint() {
    this.running=true;
    let reason='pause',description='Execution stopped';
    try {
      if (this.state?.target === 'tinyrisc' && this.conditions.length === 0) {
        const result = await this.api('/api/run?maxCycles=10000','POST',{});
        this.state = result.state;
        reason = this.state?.halted ? 'breakpoint' : 'pause';
        description = this.state?.halted ? 'TinyRisc halted' : String(result.stopReason || 'Run stopped');
      } else {
        for(let i=0;i<10000&&!this.cancelled;i++) {
          const result=await this.api('/api/step','POST',{valid:false,data:0,ready:true});
          this.state=result.state;
          if(this.state?.halted === true) {
            reason='breakpoint';description='Hardware halted';break;
          }
          if(this.conditions.some(c=>matches(this.state,c))) {
            reason='breakpoint';description='Hardware condition matched';break;
          }
          // Yield periodically so a Pause request can interrupt fast local simulators.
          if(i%32===31)await new Promise(resolve=>setImmediate(resolve));
          if(i===9999)description='Run limit: 10000 clock edges';
        }
      }
    }catch(e){description='Hardware execution failed: '+e.message;}
    finally {
      this.running=false;
      this.event('stopped',{reason,description,threadId:1,allThreadsStopped:true});
    }
  }
  dispose() { this.cancelled=true;adapters.delete(this);this.emitter.dispose(); }
}

/** Run Verilator without a shell and surface errors in VS Code Problems.
 * This complements HDL language extensions; it is not a second HDL language server.
 */
async function runVerilatorLint(document, diagnostics, output, token) {
  if (!document || !['verilog', 'systemverilog'].includes(document.languageId)) {
    return {status:'NeedsInput',diagnostic:'Open a Verilog or SystemVerilog file first.'};
  }
  if (document.isDirty) {
    return {status:'NeedsInput',diagnostic:'Save the HDL file before running Verilator lint.'};
  }
  const config = vscode.workspace.getConfiguration('sharphdl.verilator',document.uri);
  const executable = config.get('path','verilator');
  const extra = config.get('arguments',[]);
  const root = vscode.workspace.getWorkspaceFolder(document.uri)?.uri.fsPath || path.dirname(document.uri.fsPath);
  const args = ['--lint-only','--sv','--Wall','-Wno-fatal',...extra,document.uri.fsPath];
  output.appendLine('Running Verilator: '+executable+' '+args.join(' '));
  diagnostics.clear();
  if(token?.isCancellationRequested)return {status:'Cancelled'};
  return new Promise((resolve,reject)=>{
  const proc = spawn(executable,args,{cwd:root,shell:false,windowsHide:true});
  const cancellation=token?.onCancellationRequested(()=>proc.kill());
  let text='';
  proc.stdout.on('data',d=>{text+=d.toString();});
  proc.stderr.on('data',d=>{text+=d.toString();});
  proc.on('error',error=>{
    output.appendLine(String(error));
    reject(error);
  });
  proc.on('close',code=>{
    cancellation?.dispose();
    if(token?.isCancellationRequested){resolve({status:'Cancelled'});return;}
    try {
    output.appendLine(text);
    const byUri=new Map();
    for(const item of parseDiagnostics(text)) {
      const file=path.isAbsolute(item.file)?item.file:path.resolve(root,item.file);
      const uri=vscode.Uri.file(file);
      const key=uri.toString();
      if(!byUri.has(key))byUri.set(key,{uri,items:[]});
      const range=new vscode.Range(Math.max(0,item.line-1),Math.max(0,item.column-1),
        Math.max(0,item.line-1),Math.max(0,item.column));
      const diagnostic=new vscode.Diagnostic(range,item.message,
        item.severity==='error'?vscode.DiagnosticSeverity.Error:vscode.DiagnosticSeverity.Warning);
      diagnostic.source='Verilator';
      diagnostic.code=item.code;
      byUri.get(key).items.push(diagnostic);
    }
    for(const {uri,items} of byUri.values())diagnostics.set(uri,items);
    output.appendLine('Verilator exit '+code+'; '+[...byUri.values()].reduce((n,v)=>n+v.items.length,0)+' diagnostics');
    resolve({status:code===0?'Success':'Failed',exitCode:code,diagnostic:code===0?undefined:text.slice(-4096)});
    }catch(error){reject(error);}
  });
  }).catch(error=>({status:'Failed',diagnostic:error.message}));
}
function activate(context) {
  require('./editorBridge').registerBridge(vscode,context,()=>new SharpHDLAdapter());
  context.subscriptions.push(vscode.commands.registerCommand('sharphdl.addHardwareBreakpoint',async input=>{
    if(input!==undefined)return dispatchBreakpoint(hardwareConditions,'sharphdl.addHardwareBreakpoint',input);
    const choice=await vscode.window.showQuickPick(['Cycle threshold',...FIELDS,'Occupied pipeline stage'],{placeHolder:'Hardware breakpoint condition (post-edge)'});
    if(!choice)return;
    let condition;
    if(choice==='Cycle threshold'){
      const answer=await vscode.window.showInputBox({prompt:'Stop at or after clock cycle',validateInput:s=>/^\d+$/.test(s)?null:'Enter a nonnegative integer'});
      if(answer===undefined)return;
      condition={kind:'cycle',value:Number(answer)};
    } else if(choice==='Occupied pipeline stage'){
      const answer=await vscode.window.showInputBox({prompt:'Zero-based stage index',validateInput:s=>/^\d+$/.test(s)?null:'Enter a nonnegative index'});
      if(answer===undefined)return;
      condition={kind:'stage',index:Number(answer)};
    }else condition={kind:'boolean',field:choice};
    const result=dispatchBreakpoint(hardwareConditions,'sharphdl.addHardwareBreakpoint',condition);
    if(result.status!=='Success'){vscode.window.showErrorMessage(result.diagnostic);return result;}
    vscode.window.showInformationMessage('Hardware breakpoint added: '+JSON.stringify(condition));
    return result;
  }));
  context.subscriptions.push(vscode.commands.registerCommand('sharphdl.clearHardwareBreakpoints',()=>{
    return dispatchBreakpoint(hardwareConditions,'sharphdl.clearHardwareBreakpoints');
  }));
  registerVerificationExplorer(context);
  registerProjectIntegration(context);
  const diagnostics=vscode.languages.createDiagnosticCollection('SharpHDL Verilator');
  const output=vscode.window.createOutputChannel('SharpHDL Verilator');
  context.subscriptions.push(diagnostics,output,
    vscode.commands.registerCommand('sharphdl.verilatorLint',async(_,token)=>{
      const result=await runVerilatorLint(vscode.window.activeTextEditor?.document,diagnostics,output,token);
      if(!token && result.diagnostic)void vscode.window.showWarningMessage(result.diagnostic);
      return result;
    }));
  context.subscriptions.push(vscode.debug.registerDebugAdapterDescriptorFactory('sharphdl',{
    createDebugAdapterDescriptor() {
      return new vscode.DebugAdapterInlineImplementation(new SharpHDLAdapter());
    }
  }));
}
function deactivate() {}
module.exports={activate,deactivate,SharpHDLAdapter};
