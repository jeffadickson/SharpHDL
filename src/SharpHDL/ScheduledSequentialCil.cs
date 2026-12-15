using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using SharpHDL.Core;
using SharpHDL.HLS;

namespace SharpHDL
{
#nullable enable
    /// <summary>Scheduled Core hardware and its original method/IL control-state map.</summary>
    public sealed class ScheduledCilCompilation
    {
        internal ScheduledCilCompilation(ScheduledHardwareDesign design,MethodInfo method,Dictionary<string,int> offsets,
            Dictionary<string,int> encodings,InstructionControlFlow controlFlow)
        {
            Design=design;Method=method;ControlFlow=controlFlow;StateOffsets=new ReadOnlyDictionary<string,int>(offsets);
            StateEncodings=new ReadOnlyDictionary<string,int>(encodings);Symbols=PortablePdbSourceMap.Read(method);
            StateSources=new ReadOnlyDictionary<string,CilSourceSpan?>(encodings.Keys.ToDictionary(key=>key,
                key=>offsets.TryGetValue(key,out int offset)?Symbols.FindSource(offset):null));
        }
        /// <summary>Executable, backend-neutral scheduled hardware.</summary>
        public ScheduledHardwareDesign Design { get; }
        /// <summary>Checked modulo schedule for an explicitly requested loop pipeline.</summary>
        public CilLoopSchedule? LoopSchedule { get; internal init; }
        /// <summary>Original multiply sites sharing the iterative state, indexed by the saved return selector.</summary>
        public IReadOnlyList<int> IterativeMultiplySites { get; internal init; } = Array.Empty<int>();
        /// <summary>Original shift offsets indexed by the serial shifter return selector.</summary>
        public IReadOnlyList<int> IterativeShiftSites { get; internal init; } = Array.Empty<int>();
        /// <summary>Original CIL method; never executed by the compiler.</summary>
        public MethodInfo Method { get; }
        /// <summary>Validated original instruction graph, including canonical reachable cycles.</summary>
        public InstructionControlFlow ControlFlow { get; }
        /// <summary>Control-state names to original IL offsets, including load wait states.</summary>
        public IReadOnlyDictionary<string,int> StateOffsets { get; }
        /// <summary>All original offsets for states implementing several instructions, in execution order.</summary>
        public IReadOnlyDictionary<string,IReadOnlyList<int>> GroupedOffsets { get; internal init; }
            = new ReadOnlyDictionary<string,IReadOnlyList<int>>(new Dictionary<string,IReadOnlyList<int>>());
        /// <summary>All control-state names and actual scheduler register encodings, including idle.</summary>
        public IReadOnlyDictionary<string,int> StateEncodings { get; }
        /// <summary>Matched symbol availability and original sequence-point boundaries.</summary>
        public PortablePdbMethodMap Symbols { get; }
        /// <summary>Visible source spans for states, with null for idle/hidden/unmapped states.</summary>
        public IReadOnlyDictionary<string,CilSourceSpan?> StateSources { get; }
    }
#nullable restore
    public static partial class CilCompiler
    {
        /// <summary>
        /// Lower static integer/Boolean control flow and at most eight distinct uint[] RAMs
        /// through the existing decoder/stack analysis into ScheduledMachineBuilder.
        /// Unchecked 8/16-bit stack conversions truncate then sign/zero-extend to Int32;
        /// byte/sbyte/short/ushort/char storage uses declared widths and extends on load.
        /// Checked 8/16/32-bit conversions terminate on overflow with fault, conversion_overflow
        /// and fault_il diagnostics. Wide conversions remain unsupported. Ports use CLR scalar widths.
        /// Typed stack and local alias analysis reject unsafe operand roles and uncertain/null
        /// array dereferences before lowering. Local uint[] aliases track the immutable
        /// RAM bindings; reference tags support equality and truth tests, not pointer arithmetic.
        /// One instruction executes per enabled edge by default. ControlFlowBlockSize
        /// permits pure fall-through chains. RAM loads add a capture edge unless DirectRamLoads
        /// is selected. Invalid RAM accesses report fault_il before issuing.
        /// Unsupported constructs are
        /// rejected with method and IL-offset diagnostics; no legacy fallback occurs.
        /// </summary>
        public static ScheduledCilCompilation BuildScheduledSequential(MethodInfo method,string name,SequentialOptions options=null)
        {
            if(method==null)throw new ArgumentNullException(nameof(method));
            var o=options??new SequentialOptions();var body=method.GetMethodBody();var ps=method.GetParameters();
            bool Scalar(Type t)=>TryScheduledScalar(t,out _);
            // Initialize separately so instrumentation cannot introduce a
            // definite-assignment hole through the short-circuit validation.
            ScheduledScalarType returnType=default;
            bool validReturn=TryScheduledScalar(method.ReturnType,out returnType);
            if(!method.IsStatic||method.ContainsGenericParameters||body==null||body.ExceptionHandlingClauses.Count!=0||!validReturn)
                throw Error(method,0,"Scheduled sequential methods require a static CIL body, supported integer/Boolean return and no exception handlers.");
            if(o.MaxCycles<1||o.MaxCycles>1000000||o.MaxInstructions<1||o.MaxInstructions>4096)
                throw new ArgumentException("Invalid scheduled sequential instruction/clock limits.",nameof(options));
            if(o.MemoryOptions!=null)
                throw Error(method,0,"Scheduled sequential vendor memory options require an explicit Core inference policy.");
            if(!ps.Any(p=>p.ParameterType==typeof(uint[]))&&o.InitialMemory!=null)
                throw Error(method,0,"Initial memory requires a uint[] RAM argument.");
            if(body.LocalVariables.Any(v=>v.LocalType!=typeof(uint[])&&!Scalar(v.LocalType))||!body.InitLocals&&body.LocalVariables.Count>0||
                ps.Any(p=>p.ParameterType!=typeof(uint[])&&!Scalar(p.ParameterType))||ps.Count(p=>p.ParameterType==typeof(uint[]))>8)
                throw Error(method,0,"Scheduled locals/arguments must be supported scalars or uint[] aliases with at most eight distinct uint[] bindings.");
            if(Attribute.IsDefined(method.ReturnParameter,typeof(PortWidthAttribute))||ps.Any(p=>Attribute.IsDefined(p,typeof(PortWidthAttribute))))
                throw Error(method,0,"Scheduled sequential ports use CLR widths; PortWidth overrides are unsupported.");
            var ramPlans=PlanScheduledRams(method,o);
            bool hasRam=ramPlans.Length!=0;
            var list=Decode(method);
            if(list.Count>o.MaxInstructions)throw Error(method,0,"Scheduled sequential instruction limit exceeded.");
            bool SupportedInstruction(string op)=>op=="nop"||op=="ldnull"||op=="ret"||op=="dup"||op=="pop"||op=="not"||op=="neg"||
                op=="add"||op=="sub"||op=="mul"||op=="and"||op=="or"||op=="xor"||op=="ceq"||op=="clt"||op=="clt.un"||op=="cgt"||op=="cgt.un"||
                IsScheduledChecked(op)||op=="conv.i4"||op=="conv.u4"||op=="conv.i1"||op=="conv.u1"||op=="conv.i2"||op=="conv.u2"||
                op=="shl"||op=="shr"||op=="shr.un"||op=="br"||op=="br.s"||op=="switch"||Conditional(op)||
                op=="ldlen"||op=="ldelem.u4"||op=="ldelem.i4"||op=="stelem.i4"||
                op.StartsWith("ldc.i4")||op=="ldarg"||op=="ldarg.s"||op.StartsWith("ldarg.")||
                op=="starg"||op=="starg.s"||op=="ldloc"||op=="ldloc.s"||op.StartsWith("ldloc.")||
                op=="stloc"||op=="stloc.s"||op.StartsWith("stloc.");
            foreach(var ins in list)if(!SupportedInstruction(ins.Name))
                throw Error(method,ins.Offset,"Unsupported scheduled sequential opcode "+ins.Name+"; use the documented subset or the explicit legacy backend.");
            var code=list.ToDictionary(i=>i.Offset);
            var successors=new Dictionary<int,IReadOnlyList<int>>();
            foreach(var ins in list)
            {
                var targets=Successors(ins).ToArray();
                foreach(int target in targets)if(!code.ContainsKey(target))
                    throw Error(method,ins.Offset,"Invalid branch target "+target+"; target must be an instruction boundary.");
                successors.Add(ins.Offset,targets);
            }
            InstructionControlFlow flow;
            try { flow=InstructionControlFlow.Analyze(successors); }
            catch(ArgumentException error) { throw Error(method,0,error.Message); }
            var typedStacks=ValidateRefinedScheduledStack(method,list,flow,ramPlans);
            if(o.ControlFlowBlockSize is <1 or >16 || (o.ControlFlowBlockSize!=1 && o.LoopInitiationInterval.HasValue))
                throw Error(method,0,"ControlFlowBlockSize must be 1–16 and cannot combine grouping with LoopInitiationInterval.");
            if(o.ShareIterativeShifter && o.LoopInitiationInterval.HasValue)
                throw Error(method,0,"ShareIterativeShifter cannot serve an overlapping LoopInitiationInterval.");
            if(o.ShareIterativeMultiplier && o.LoopMultiplyLatency!=1)
                throw Error(method,0,"ShareIterativeMultiplier replaces the dedicated LoopMultiplyLatency profile.");
            if(o.LoopMultiplyLatency!=1 && !o.LoopInitiationInterval.HasValue)
                throw Error(method,0,"LoopMultiplyLatency requires LoopInitiationInterval.");
            if(o.ShareLoopArithmetic && (!o.LoopInitiationInterval.HasValue || o.LoopMultiplyLatency!=1))
                throw Error(method,0,"ShareLoopArithmetic requires LoopInitiationInterval and LoopMultiplyLatency=1.");
            if(o.LoopInitiationInterval is int goal)
                return PipelineCountedLoop(method,name,o,list,flow,ramPlans,goal);
            var heights=typedStacks.ToDictionary(p=>p.Key,p=>p.Value.Length);
            int maxStack=heights.Values.Max();
            var b=new ScheduledMachineBuilder(name);var start=b.Input("start",1);
            var advance=o.Stallable?b.Input("advance",1):null;
            var busy=b.Register("busy_state",1);var done=b.Register("done_state",1);
            var fault=b.Register("fault_state",1);var timeout=b.Register("timeout_state",1);
            // Constant-zero diagnostic outputs cost no registers in unchecked kernels.
            bool hasChecked=list.Any(i=>IsScheduledChecked(i.Name));
            var overflow=hasChecked?b.Register("conversion_overflow_state",1):null;
            var faultIl=hasChecked||hasRam?b.Register("fault_il_state",32):null;
            var result=b.Register("result_state",returnType.PortWidth);
            int cw=1;while((1<<cw)<=o.MaxCycles)cw++;
            var cycles=b.Register("cycles",cw);
            var args=new ScheduledRegister[ps.Length];var captured=new List<(ScheduledRegister Register,ScheduledValue Input)>();
            var argumentTypes=new ScheduledScalarType[ps.Length];
            for(int i=0;i<ps.Length;i++)if(ps[i].ParameterType!=typeof(uint[]))
            {
                TryScheduledScalar(ps[i].ParameterType,out argumentTypes[i]);
                var input=b.Input("arg"+i,argumentTypes[i].PortWidth);
                args[i]=b.Register("saved_arg"+i,argumentTypes[i].StorageWidth);
                captured.Add((args[i],input.Resize(argumentTypes[i].StorageWidth)));
            }
            // References are null/origin tags, never runtime heap addresses.
            int tagWidth=1;while((1<<tagWidth)<=ramPlans.Length)tagWidth++;
            var localTypes=body.LocalVariables.Select(v=>{if(v.LocalType==typeof(uint[]))return new ScheduledScalarType(tagWidth,tagWidth,false);TryScheduledScalar(v.LocalType,out var type);return type;}).ToArray();
            var locals=localTypes.Select((type,i)=>b.Register("local"+i,type.StorageWidth)).ToArray();
            var stack=Enumerable.Range(0,maxStack).Select(i=>b.Register("stack"+i,32)).ToArray();
            var idle=b.State("idle");var reachable=list.Where(i=>heights.ContainsKey(i.Offset)).ToArray();
            var groups=ScheduleBlocks(reachable,flow,o.ControlFlowBlockSize);
            var states=groups.ToDictionary(g=>g[0].Offset,g=>b.State("IL_"+g[0].Offset.ToString("x4")));
            var waits=reachable.Where(i=>!o.DirectRamLoads&&(i.Name=="ldelem.u4"||i.Name=="ldelem.i4"))
                .ToDictionary(i=>i.Offset,i=>b.State("wait_IL_"+i.Offset.ToString("x4")));
            var rejected=b.State("invalid_control");
            string Target(int offset)=>states.ContainsKey(offset)?states[offset].Name:rejected.Name;
            var one=b.Constant(1,1);var zero=b.Constant(1,0);
            ScheduledValue K32(int value)=>b.Constant(32,unchecked((uint)value));
            var zero32=K32(0);
            var rams=ramPlans.GroupBy(r=>r.Tag).Select(g=>g.First()).Select(r=>(Plan:r,Memory:b.Memory(r.Tag==1?"data":"data_arg"+r.Parameter,32,r.Depth,r.Initial))).ToArray();
            var readData=hasRam&&!o.DirectRamLoads?b.Register("ram_read_data",32):null;
            var multiplier=o.ShareIterativeMultiplier?null:b.ArithmeticResource("cil_multiplier",HardwareOperation.Multiply,32);
            var sites=reachable.Where(i=>o.ShareIterativeMultiplier && i.Name=="mul").ToArray();
            var live=cycles.Value.LessThan(b.Constant(cw,o.MaxCycles));var expired=live.Not();
            void Stop(ScheduledState state,ScheduledValue condition,bool failed,bool timedOut=false)
            {
                state.Assign(busy,zero,condition).Assign(done,one,condition)
                    .Assign(fault,failed?one:zero,condition).Assign(timeout,timedOut?one:zero,condition)
                    .Transition("idle",condition);
            }
            Stop(rejected,one,true);
            var extraStates=new List<ScheduledState>();
            if(sites.Length!=0)
            {
                var step=b.State("mul_step");
                extraStates.Add(step);
                int bits=1;
                while((1<<bits)<sites.Length)bits++;
                var site=b.Register("mul_return",bits);
                var left=b.Register("mul_left",32);
                var right=b.Register("mul_right",32);
                var acc=b.Register("mul_acc",32);
                var remaining=b.Register("mul_remaining",5);
                ScheduledValue Digit(ScheduledValue a,ScheduledValue digit)=>
                    ScheduledValue.Select(digit.And(K32(1)).Equal(K32(1)),a,zero32);
                // One shared addition for bits 1..31. The issue edge consumes
                // bit zero, so each site blocks for exactly 32 enabled edges.
                var sum=acc.Value.Add(Digit(left.Value,right.Value));
                var last=remaining.Value.Equal(b.Constant(5,1));
                Stop(step,expired,true,true);
                step.Assign(cycles,cycles.Value.Add(b.Constant(cw,1)),live)
                    .Assign(left,left.Value.ShiftLeft(1),live).Assign(right,right.Value.ShiftRight(1),live)
                    .Assign(acc,sum,live).Assign(remaining,remaining.Value.Subtract(b.Constant(5,1)),live);
                for(int index=0;index<sites.Length;index++)
                {
                    var ins=sites[index];
                    int slot=heights[ins.Offset]-2;
                    var a=stack[slot].Value;var digit=stack[slot+1].Value;
                    var tag=b.Constant(bits,index);
                    states[ins.Offset].Assign(site,tag,live).Assign(remaining,b.Constant(5,31),live)
                        .Assign(left,a.ShiftLeft(1),live).Assign(right,digit.ShiftRight(1),live)
                        .Assign(acc,Digit(a,digit),live).Transition(step.Name,live);
                    var retire=live.And(last).And(site.Value.Equal(tag));
                    step.Assign(stack[slot],sum,retire).Transition(Target(ins.Next),retire);
                }
                step.Transition(step.Name,live.And(last.Not()));
            }
            var shifts=reachable.Where(i=>o.ShareIterativeShifter && i.Name is "shl" or "shr" or "shr.un").ToArray();
            if(shifts.Length!=0)
            {
                var step=b.State("shift_step");
                extraStates.Add(step);
                Stop(step,expired,true,true);
                step.Assign(cycles,cycles.Value.Add(b.Constant(cw,1)),live);
                BindSerialShifts(b,step,shifts,states,heights,stack,live,Target);
            }
            var clear=new[]{done,fault,timeout,result,cycles}.Concat(locals).Concat(stack);
            foreach(var register in clear)idle.Assign(register,b.Constant(register.Width,0),start);
            if(hasChecked)idle.Assign(overflow,zero,start);
            if(faultIl!=null)idle.Assign(faultIl,zero32,start);
            // busy is separate because earlier guarded assignments have priority.
            idle.Assign(busy,one,start);
            foreach(var pair in captured)idle.Assign(pair.Register,pair.Input,start);
            idle.Transition(states[reachable[0].Offset].Name,start);
            ScheduledValue Compare(string test,ScheduledValue left,ScheduledValue right,bool unsigned)
                =>test=="eq"?left.Equal(right):test=="lt"?(unsigned?left.LessThan(right):left.SignedLessThan(right)):
                    (unsigned?right.LessThan(left):right.SignedLessThan(left));
            foreach(var group in groups)
            {
                var state=states[group[0].Offset];
                Stop(state,expired,true,true);state.Assign(cycles,cycles.Value.Add(b.Constant(cw,1)),live);
                if(o.ShareIterativeMultiplier && group[0].Name=="mul")continue;
                if(o.ShareIterativeShifter && group[0].Name is "shl" or "shr" or "shr.un")continue;
                // Forward same-edge values symbolically. Registers observe only the
                // final live definitions, never a priority mux over intermediate writes.
                var pending=new SortedDictionary<int,ScheduledValue>();
                foreach(var instruction in group) Emit(instruction);
                void Emit(Instruction ins)
                {
                    int h=heights[ins.Offset];string op=ins.Name;
                    ScheduledValue Top(int n)=>pending.TryGetValue(h-1-n,out var value)?value:stack[h-1-n].Value;
                    void Push(int slot,ScheduledValue value)=>pending[slot]=value;
                    string next=op=="ret"||op=="br"||op=="br.s"?"idle":Target(group[^1].Next);
                    if(op=="ret"){state.Assign(result,Top(0).Resize(returnType.PortWidth),live);Stop(state,live,false);return;}
                    if(IsScheduledChecked(op))
                    {
                        var conversion=ScheduledClrChecked(b,Top(0),op);
                        var failed=live.And(conversion.Fits.Not());var valid=live.And(conversion.Fits);
                        Stop(state,failed,true);
                        state.Assign(overflow,one,failed).Assign(faultIl,K32(ins.Offset),failed)
                            .Assign(stack[h-1],conversion.Value,valid).Transition(next,valid);
                        return;
                    }
                    if(op=="br"||op=="br.s"){state.Transition(Target((int)ins.Operand),live);return;}
                    if(Conditional(op))
                    {
                        ScheduledValue condition;
                        if(op.StartsWith("brtrue")||op.StartsWith("brfalse"))
                        {condition=Top(0).Equal(zero32);if(op.StartsWith("brtrue"))condition=condition.Not();}
                        else
                        {
                            string test=op.Substring(0,3);
                            condition=Compare(test=="beq"||test=="bne"?"eq":test=="blt"||test=="bge"?"lt":"gt",Top(1),Top(0),op.Contains(".un"));
                            if(test=="bne"||test=="ble"||test=="bge")condition=condition.Not();
                        }
                        state.Transition(Target((int)ins.Operand),live.And(condition)).Transition(next,live);return;
                    }
                    if(op=="switch")
                    {int[] targets=(int[])ins.Operand;for(int i=0;i<targets.Length;i++)state.Transition(Target(targets[i]),live.And(Top(0).Equal(K32(i))));state.Transition(next,live);return;}
                    if(op=="ldelem.u4"||op=="ldelem.i4"||op=="stelem.i4")
                    {
                        if(!hasRam)throw Error(method,ins.Offset,"RAM access requires uint[] argument.");
                        bool write=op=="stelem.i4";var address=Top(write?1:0);var reference=Top(write?2:1);var valid=zero;
                        foreach(var r in rams)
                        {
                            var access=reference.Equal(K32(r.Plan.Tag)).And(address.LessThan(K32(r.Plan.Depth)));
                            valid=valid.Or(access);var enabled=live.And(access);
                            if(write)state.Write(r.Memory,address.Resize(r.Plan.AddressWidth),Top(0),enabled);
                            // Both operands are consumed on this edge. Reusing the
                            // reference slot preserves the synchronous read boundary.
                            else state.Read(r.Memory,address.Resize(r.Plan.AddressWidth),o.DirectRamLoads?stack[h-2]:readData,enabled);
                        }
                        // Independent lowerer guard: invalid tags and per-origin bounds
                        // never issue a memory operation or silently produce a value.
                        var invalid=live.And(valid.Not());
                        Stop(state,invalid,true);
                        state.Assign(faultIl,K32(ins.Offset),invalid);
                        if(write||o.DirectRamLoads)state.Transition(next,live.And(valid));
                        else
                        {
                            state.Transition(waits[ins.Offset].Name,live.And(valid));
                            var wait=waits[ins.Offset];Stop(wait,expired,true,true);
                            wait.Assign(cycles,cycles.Value.Add(b.Constant(cw,1)),live).Assign(stack[h-2],readData.Value,live).Transition(next,live);
                        }
                        return;
                    }
                    if(op.StartsWith("ldc.i4"))Push(h,K32(op=="ldc.i4.m1"?-1:op=="ldc.i4"||op=="ldc.i4.s"?(int)ins.Operand:int.Parse(op.Substring(7))));
                    else if(op=="ldarg"||op=="ldarg.s"||op.StartsWith("ldarg."))
                    {int index=VarIndex(ins,"ldarg");Push(h,args[index] is null?K32(ramPlans.Single(r=>r.Parameter==index).Tag):argumentTypes[index].Load(args[index].Value));}
                    else if(op=="ldnull")Push(h,zero32);
                    else if(op=="starg"||op=="starg.s")
                    {int index=(int)ins.Operand;if(args[index]==null)throw Error(method,ins.Offset,"Cannot reassign RAM reference.");state.Assign(args[index],argumentTypes[index].Store(Top(0)),live);}
                    else if(op=="ldloc"||op=="ldloc.s"||op.StartsWith("ldloc."))
                    {int index=VarIndex(ins,"ldloc");Push(h,localTypes[index].Load(locals[index].Value));}
                    else if(op=="stloc"||op=="stloc.s"||op.StartsWith("stloc."))
                    {int index=VarIndex(ins,"stloc");state.Assign(locals[index],localTypes[index].Store(Top(0)),live);}
                    else if(op=="dup")Push(h,Top(0));
                    else if(op=="not")Push(h-1,Top(0).Not());
                    else if(op=="neg")Push(h-1,zero32.Subtract(Top(0)));
                    else if(op=="conv.i1"||op=="conv.u1"||op=="conv.i2"||op=="conv.u2")Push(h-1,ScheduledClrNarrow(Top(0),op));
                    else if(op=="shl"||op=="shr"||op=="shr.un")Push(h-2,ScheduledClrShift(b,Top(1),Top(0),op));
                    else if(op=="ldlen")
                    {
                        if(!hasRam)throw Error(method,ins.Offset,"ldlen requires RAM.");var length=zero32;var valid=zero;
                        foreach(var r in rams){var match=Top(0).Equal(K32(r.Plan.Tag));valid=valid.Or(match);length=ScheduledValue.Select(match,K32(r.Plan.Depth),length);}
                        Stop(state,live.And(valid.Not()),true);Push(h-1,length);
                    }
                    else if(op=="ceq"||op.StartsWith("clt")||op.StartsWith("cgt"))Push(h-2,Compare(op.Substring(1,2),Top(1),Top(0),op.EndsWith(".un")).Resize(32));
                    else if(op=="mul")Push(h-2,state.Compute(multiplier,Top(1),Top(0),live));
                    else if(op=="add")Push(h-2,Top(1).Add(Top(0)));
                    else if(op=="sub")Push(h-2,Top(1).Subtract(Top(0)));
                    else if(op=="and")Push(h-2,Top(1).And(Top(0)));
                    else if(op=="or")Push(h-2,Top(1).Or(Top(0)));
                    else if(op=="xor")Push(h-2,Top(1).Xor(Top(0)));
                    // nop/pop/32-bit conversions need no data movement.
                    if(ins!=group[^1])return;
                    foreach(var pair in pending)
                        if(group.Length==1 || pair.Key<heights[ins.Next])state.Assign(stack[pair.Key],pair.Value,live);
                    state.Transition(next,live);
                }
            }
            b.Output("busy",busy.Value);b.Output("done",done.Value);b.Output("fault",fault.Value);
            b.Output("timeout",timeout.Value);b.Output("assertion_failed",zero);b.Output("result",result.Value);
            b.Output("conversion_overflow",hasChecked?overflow.Value:zero);b.Output("fault_il",faultIl?.Value??zero32);
            var accept=b.InState(idle).And(start);
            b.Output("accept",o.Stallable?accept.And(advance):accept);
            var offsets=states.ToDictionary(p=>p.Value.Name,p=>p.Key);
            foreach(var pair in waits)offsets.Add(pair.Value.Name,pair.Key);
            var encodings=new[]{idle}.Concat(states.Values).Concat(waits.Values).Concat(new[]{rejected}).Concat(extraStates).ToDictionary(s=>s.Name,s=>s.Encoding);
            var grouped=groups.Where(g=>g.Length>1).ToDictionary(g=>Target(g[0].Offset),
                g=>(IReadOnlyList<int>)Array.AsReadOnly(g.Select(i=>i.Offset).ToArray()));
            return new ScheduledCilCompilation(o.Stallable?b.Lower(advance):b.Lower(),method,offsets,encodings,flow)
                {GroupedOffsets=new ReadOnlyDictionary<string,IReadOnlyList<int>>(grouped),
                 IterativeMultiplySites=Array.AsReadOnly(sites.Select(s=>s.Offset).ToArray()),
                 IterativeShiftSites=Array.AsReadOnly(shifts.Select(s=>s.Offset).ToArray())};
        }

        // Only chain pure stack operations across single-entry fall-through edges.
        // In particular, never speculate through an access, checked conversion or branch.
        static List<Instruction[]> ScheduleBlocks(Instruction[] code,InstructionControlFlow flow,int limit)
        {
            static bool Pure(string op)=>op is "add" or "sub" or "neg" or "not" or "and" or "or" or "xor"
                or "ceq" or "clt" or "clt.un" or "cgt" or "cgt.un" or "dup" or "pop" or "nop" or "ldnull"
                || op.StartsWith("ldc.i4",StringComparison.Ordinal) || op.StartsWith("ldarg",StringComparison.Ordinal)
                || op.StartsWith("ldloc",StringComparison.Ordinal);
            var incoming=flow.ReachableOffsets.SelectMany(i=>flow.Successors[i]).CountBy(i=>i).ToDictionary();
            var blocks=new List<Instruction[]>();
            // Visit each instruction exactly once. A cut starts a fresh
            // budget regardless of its absolute position in the method.
            int start=0;
            foreach(int end in Enumerable.Range(1,code.Length))
            {
                if(end<code.Length && end-start<limit && code[end-1].Next==code[end].Offset
                    && Pure(code[end-1].Name) && Pure(code[end].Name) && incoming[code[end].Offset]==1)
                    continue;
                blocks.Add(code[start..end]);
                start=end;
            }
            return blocks;
        }
    }
}
