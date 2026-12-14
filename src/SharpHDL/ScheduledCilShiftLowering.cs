#nullable enable
using System;
using System.Collections.Generic;
using SharpHDL.HLS;

namespace SharpHDL;

public static partial class CilCompiler
{
    // Issue captures the operands once. Zero distance bypasses the service
    // state so the five-bit down-counter cannot underflow on that path.
    private static void BindSerialShifts(ScheduledMachineBuilder b,ScheduledState step,Instruction[] sites,
        Dictionary<int,ScheduledState> states,Dictionary<int,int> heights,ScheduledRegister[] stack,
        ScheduledValue live,Func<int,string> target)
    {
        int bits=1;
        while((1<<bits)<sites.Length)bits++;
        var site=b.Register("shift_return",bits);
        var word=b.Register("shift_word",32);
        var remaining=b.Register("shift_remaining",5);
        var left=b.Register("shift_left",1);
        var signed=b.Register("shift_signed",1);
        var shifted=ScheduledValue.Select(left.Value,word.Value.ShiftLeft(1),
            ScheduledValue.Select(signed.Value,word.Value.ArithmeticShiftRight(1),word.Value.ShiftRight(1)));
        var last=remaining.Value.Equal(b.Constant(5,1));
        step.Assign(word,shifted,live)
            .Assign(remaining,remaining.Value.Subtract(b.Constant(5,1)),live);
        for(int index=0;index<sites.Length;index++)
        {
            var ins=sites[index];
            int slot=heights[ins.Offset]-2;
            var tag=b.Constant(bits,index);
            var count=stack[slot+1].Value.Resize(5);
            var bypass=count.Equal(b.Constant(5,0));
            states[ins.Offset].Assign(site,tag,live).Assign(word,stack[slot].Value,live)
                .Assign(left,b.Constant(1,ins.Name=="shl"?1:0),live)
                .Assign(signed,b.Constant(1,ins.Name=="shr"?1:0),live)
                .Assign(remaining,count,live)
                .Transition(target(ins.Next),live.And(bypass)).Transition(step.Name,live.And(bypass.Not()));
            var retire=live.And(last).And(site.Value.Equal(tag));
            step.Assign(stack[slot],shifted,retire).Transition(target(ins.Next),retire);
        }
        step.Transition(step.Name,live.And(last.Not()));
    }

    // SharpHDL's CLR-compatible Int32 policy uses only the five low count bits. Build a fixed
    // five-stage barrel shifter: negative and oversized counts are masked rather
    // than interpreted as hardware widths or host-time shift amounts.
    private static ScheduledValue ScheduledClrShift(ScheduledMachineBuilder builder,ScheduledValue value,ScheduledValue count,string opcode)
    {
        if(value.Width!=32||count.Width!=32)
            throw new ArgumentException("Scheduled CLR shifts require 32-bit stack values.");
        if(opcode is not ("shl" or "shr" or "shr.un"))
            throw new ArgumentException("Unsupported scheduled shift opcode.",nameof(opcode));
        var zero=builder.Constant(32,0);
        for(int bit=0;bit<5;bit++)
        {
            int distance=1<<bit;
            var selected=count.And(builder.Constant(32,distance)).Equal(zero).Not();
            var shifted=opcode=="shl"?value.ShiftLeft(distance):
                opcode=="shr"?value.ArithmeticShiftRight(distance):value.ShiftRight(distance);
            value=ScheduledValue.Select(selected,shifted,value);
        }
        return value;
    }
}
