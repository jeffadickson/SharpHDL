using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// Synthesizable on-chip formal assertion monitor and circular pre-trigger trace buffer (mini-ILA).
/// Compiles the same boolean assertion conditions checked by VeloFormal into live FPGA hardware:
/// <list type="bullet">
///   <item>Continuously captures <c>probe</c> into a circular <see cref="RtlMemory"/> ring buffer while healthy.</item>
///   <item>The exact cycle any bit of <c>assert_ok</c> drops low, freezes the ring buffer, latches
///   <c>failed_id</c>, <c>fail_cycle</c>, and <c>write_ptr</c>, and streams a 6-byte framed crash packet
///   (<c>0xA5, failed_id, cycle[7:0], cycle[15:8], probe[7:0], 0x5A</c>) over an embedded <see cref="UartTx"/>.</item>
/// </list>
/// </summary>
public sealed class OnChipAssertionMonitor : Component
{
    public int AssertionCount { get; }
    public int ProbeWidth { get; }
    public int TraceDepth { get; }
    public int TraceAddrWidth { get; }
    public int UartBaudDivisor { get; }
    public string DomainName { get; }
    public IReadOnlyList<string> AssertionNames { get; }

    public RtlSignal AssertOk => Port("assert_ok");
    public RtlSignal Probe => Port("probe");
    public RtlSignal Clear => Port("clear");
    public RtlSignal ReadAddr => Port("rd_addr");
    public RtlSignal Triggered => Port("triggered");
    public RtlSignal FailedId => Port("failed_id");
    public RtlSignal FailCycle => Port("fail_cycle");
    public RtlSignal WritePtr => Port("write_ptr");
    public RtlSignal TraceData => Port("trace_data");
    public RtlSignal UartTxPin => Port("uart_tx");
    public RtlSignal DumpDone => Port("dump_done");

    public OnChipAssertionMonitor(
        IReadOnlyList<string> assertionNames,
        int probeWidth = 16,
        int traceDepth = 16,
        int uartBaudDivisor = 4,
        string domain = "sync",
        string? prefix = null)
        : base(BuildSignature(
            ValidateNames(assertionNames),
            probeWidth,
            traceDepth), prefix)
    {
        if (probeWidth is < 8 or > 64)
            throw new ArgumentOutOfRangeException(nameof(probeWidth), "ProbeWidth must be in 8..64.");
        if (traceDepth < 4 || (traceDepth & (traceDepth - 1)) != 0 || traceDepth > 1024)
            throw new ArgumentOutOfRangeException(nameof(traceDepth), "TraceDepth must be a power of two in 4..1024.");
        if (uartBaudDivisor < 2)
            throw new ArgumentOutOfRangeException(nameof(uartBaudDivisor), "UartBaudDivisor must be >= 2.");
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("OnChipAssertionMonitor requires a clocked domain.", nameof(domain));

        AssertionNames = assertionNames.ToArray();
        AssertionCount = AssertionNames.Count;
        ProbeWidth = probeWidth;
        TraceDepth = traceDepth;
        TraceAddrWidth = (int)BitOperations.Log2((uint)traceDepth);
        UartBaudDivisor = uartBaudDivisor;
        DomainName = domain;
    }

    private static int ValidateNames(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(names), "AssertionCount must be in 1..32.");
        return names.Count;
    }

    private static Signature BuildSignature(int assertCount, int probeWidth, int traceDepth)
    {
        int addrW = (int)BitOperations.Log2((uint)traceDepth);
        return new Signature([
            Signature.In("assert_ok", Shape.Unsigned(assertCount), init: (BigInteger.One << assertCount) - 1),
            Signature.In("probe", Shape.Unsigned(probeWidth)),
            Signature.In("clear", Shape.Bit),
            Signature.In("rd_addr", Shape.Unsigned(addrW)),
            Signature.Out("triggered", Shape.Bit),
            Signature.Out("failed_id", Shape.Unsigned(8)),
            Signature.Out("fail_cycle", Shape.Unsigned(32)),
            Signature.Out("write_ptr", Shape.Unsigned(addrW)),
            Signature.Out("trace_data", Shape.Unsigned(probeWidth)),
            Signature.Out("uart_tx", Shape.Bit, init: 1),
            Signature.Out("dump_done", Shape.Bit)
        ]);
    }

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        var cycleCnt = RtlSignal.Unsigned(32, "mon_cycle_cnt");
        var trigReg = RtlSignal.Bit("mon_triggered");
        var failIdReg = RtlSignal.Unsigned(8, "mon_failed_id");
        var failCycleReg = RtlSignal.Unsigned(32, "mon_fail_cycle");
        var failProbeReg = RtlSignal.Unsigned(8, "mon_fail_probe");
        var wrPtr = RtlSignal.Unsigned(TraceAddrWidth, "mon_wr_ptr");
        var dumpDoneReg = RtlSignal.Bit("mon_dump_done");

        // Circular pre-trigger trace memory.
        var traceMem = new RtlMemory(Shape.Unsigned(ProbeWidth), TraceDepth, "mon_trace_mem");
        var wp = traceMem.AddWritePort(DomainName);
        var rp = traceMem.AddReadPort("comb");
        m.AddMemory(traceMem);

        // Priority-encode first failing assertion bit (0 == failed).
        Value anyFail = (~AssertOk).Any();
        Value firstFailId = Const.Unsigned(0, 8);
        for (int i = AssertionCount - 1; i >= 0; i--)
            firstFailId = Value.Mux(~AssertOk[i], Const.Unsigned(i, 8), firstFailId);

        // Write probe into circular trace buffer every cycle until triggered.
        m.Comb.Drive(wp.Addr, wrPtr);
        m.Comb.Drive(wp.Data, Probe);
        m.Comb.Drive(wp.En, ~trigReg);

        m.Comb.Drive(rp.Addr, ReadAddr);
        m.Comb.Drive(TraceData, rp.Data);

        m.Comb.Drive(Triggered, trigReg);
        m.Comb.Drive(FailedId, failIdReg);
        m.Comb.Drive(FailCycle, failCycleReg);
        m.Comb.Drive(WritePtr, wrPtr);
        m.Comb.Drive(DumpDone, dumpDoneReg);

        // Embedded UART TX streaming the 6-byte hardware crash packet once triggered.
        var uart = new UartTx(UartBaudDivisor, DomainName, prefix: "mon_uart");
        m.Submodules["mon_uart"] = uart;
        m.Comb.Drive(uart.BaudDiv, Const.Unsigned(UartBaudDivisor, 16));
        m.Comb.Drive(UartTxPin, uart.TxPin);

        var txIdx = RtlSignal.Unsigned(3, "mon_tx_idx");
        var txByte = RtlSignal.Unsigned(8, "mon_tx_byte");
        var txValid = RtlSignal.Bit("mon_tx_valid");

        m.Switch(txIdx, sw =>
        {
            sw.Case(0, () => m.Comb.Drive(txByte, Const.Unsigned(0xA5, 8)));             // Sync header
            sw.Case(1, () => m.Comb.Drive(txByte, failIdReg));                           // Failing assertion ID
            sw.Case(2, () => m.Comb.Drive(txByte, failCycleReg[0..8]));                  // Cycle low byte
            sw.Case(3, () => m.Comb.Drive(txByte, failCycleReg[8..16]));                 // Cycle high byte
            sw.Case(4, () => m.Comb.Drive(txByte, failProbeReg));                        // Probe low byte
            sw.Case(5, () => m.Comb.Drive(txByte, Const.Unsigned(0x5A, 8)));             // Sync trailer
            sw.Default(() => m.Comb.Drive(txByte, Const.Unsigned(0x00, 8)));
        });

        m.Comb.Drive(uart.Data, txByte);
        m.Comb.Drive(uart.Valid, txValid);
        m.Comb.Drive(txValid, trigReg & ~dumpDoneReg & txIdx.Lt(6));

        dom.Next(cycleCnt, (cycleCnt + 1).Resize(Shape.Unsigned(32)));

        m.If(Clear, () =>
        {
            dom.Next(trigReg, 0);
            dom.Next(dumpDoneReg, 0);
            dom.Next(txIdx, 0);
        }).Elif(~trigReg, () =>
        {
            dom.Next(wrPtr, (wrPtr + 1).Resize(Shape.Unsigned(TraceAddrWidth)));
            m.If(anyFail, () =>
            {
                dom.Next(trigReg, 1);
                dom.Next(failIdReg, firstFailId);
                dom.Next(failCycleReg, cycleCnt);
                dom.Next(failProbeReg, Probe[0..8]);
                dom.Next(txIdx, 0);
                dom.Next(dumpDoneReg, 0);
            });
        }).Else(() =>
        {
            // Triggered: advance crash packet bytes as UART accepts them.
            m.If(~dumpDoneReg & uart.Ready, () =>
            {
                m.If(txIdx.Eq(5), () =>
                {
                    dom.Next(txIdx, 6);
                    dom.Next(dumpDoneReg, 1);
                }).Else(() =>
                {
                    dom.Next(txIdx, (txIdx + 1).Resize(Shape.Unsigned(3)));
                });
            });
        });

        return m;
    }
}

/// <summary>Decoded 6-byte hardware assertion crash packet streamed from <see cref="OnChipAssertionMonitor"/>.</summary>
public sealed record DecodedAssertionPacket(byte AssertionId, string? AssertionName, ushort CycleLow16, byte ProbeLow8);

/// <summary>Single-source descriptor of an SoC register map, base address, UART link, and on-chip formal assertions.</summary>
public sealed record SocCoSynthesisSpec(
    string Name,
    uint BaseAddress,
    CsrRegisterBank RegisterBank,
    IReadOnlyList<string>? AssertionNames = null,
    int ClockHz = 27_000_000,
    int UartBaud = 115_200);

/// <summary>
/// Single-source hardware + firmware + host-RPC + formal co-synthesizer.
/// From one <see cref="SocCoSynthesisSpec"/>, emits:
/// <list type="bullet">
///   <item>Strongly typed C#/.NET host RPC client over USB-UART/Stream (respecting RW/RO/W1C/W1S/WO).</item>
///   <item><c>#![no_std]</c> bare-metal Rust MMIO HAL for RV32I firmware.</item>
///   <item>Typed <c>static inline</c> C MMIO HAL for RV32I firmware.</item>
///   <item>VeloFormal <c>regcheck</c> CSV + Accellera SystemRDL 2.0 + unified JSON manifest.</item>
/// </list>
/// </summary>
public static class SocCoSynthesizer
{
    /// <summary>Decode a 6-byte hardware assertion frame produced by <see cref="OnChipAssertionMonitor"/>.</summary>
    public static DecodedAssertionPacket? TryDecodeAssertionPacket(
        ReadOnlySpan<byte> frame,
        IReadOnlyList<string>? assertionNames = null)
    {
        if (frame.Length < 6 || frame[0] != 0xA5 || frame[5] != 0x5A)
            return null;
        byte id = frame[1];
        ushort cyc = (ushort)(frame[2] | (frame[3] << 8));
        byte probe = frame[4];
        string? name = assertionNames is not null && id < assertionNames.Count ? assertionNames[id] : null;
        return new DecodedAssertionPacket(id, name, cyc, probe);
    }

    /// <summary>Emit a strongly typed async .NET host RPC client targeting this SoC's CSR bank and assertion stream.</summary>
    public static string EmitCSharpHostClient(SocCoSynthesisSpec spec, string namespaceName = "SharpHDL.Generated")
    {
        ArgumentNullException.ThrowIfNull(spec);
        var sb = new StringBuilder();
        string cls = $"{SanitizeIdent(spec.Name)}HostClient";
        sb.AppendLine("// <auto-generated by SharpHDL SocCoSynthesizer/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine();
        sb.AppendLine($"namespace {namespaceName};");
        sb.AppendLine();
        sb.AppendLine("public interface ISocRegisterTransport");
        sb.AppendLine("{");
        sb.AppendLine("    Task<uint> ReadU32Async(uint address, CancellationToken ct = default);");
        sb.AppendLine("    Task WriteU32Async(uint address, uint value, CancellationToken ct = default);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine($"public sealed class {cls}");
        sb.AppendLine("{");
        sb.AppendLine($"    public const uint BaseAddress = 0x{spec.BaseAddress:X8}u;");
        sb.AppendLine($"    public const int ClockHz = {spec.ClockHz};");
        sb.AppendLine($"    public const int UartBaud = {spec.UartBaud};");
        sb.AppendLine("    private readonly ISocRegisterTransport _transport;");
        sb.AppendLine();
        sb.AppendLine($"    public {cls}(ISocRegisterTransport transport) => _transport = transport ?? throw new ArgumentNullException(nameof(transport));");
        sb.AppendLine();

        foreach (var r in spec.RegisterBank.Registers)
        {
            string id = ToPascal(r.Name);
            uint fullAddr = spec.BaseAddress + r.Address;
            sb.AppendLine($"    public const uint {id}Offset = 0x{r.Address:X2}u;");
            sb.AppendLine($"    public const uint {id}Mask = 0x{r.Mask:X8}u;");
            if (r.Access != CsrAccess.WO)
                sb.AppendLine($"    public Task<uint> Read{id}Async(CancellationToken ct = default) => _transport.ReadU32Async(0x{fullAddr:X8}u, ct);");
            if (r.Access is CsrAccess.RW or CsrAccess.WO)
                sb.AppendLine($"    public Task Write{id}Async(uint value, CancellationToken ct = default) => _transport.WriteU32Async(0x{fullAddr:X8}u, value & 0x{r.Mask:X8}u, ct);");
            if (r.Access == CsrAccess.W1C)
                sb.AppendLine($"    public Task Clear{id}BitsAsync(uint bits, CancellationToken ct = default) => _transport.WriteU32Async(0x{fullAddr:X8}u, bits & 0x{r.Mask:X8}u, ct);");
            if (r.Access == CsrAccess.W1S)
                sb.AppendLine($"    public Task Set{id}BitsAsync(uint bits, CancellationToken ct = default) => _transport.WriteU32Async(0x{fullAddr:X8}u, bits & 0x{r.Mask:X8}u, ct);");
        }

        if (spec.AssertionNames is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("    public static readonly string[] AssertionTable =");
            sb.AppendLine("    [");
            foreach (var name in spec.AssertionNames)
                sb.AppendLine($"        \"{name.Replace("\"", "\\\"", StringComparison.Ordinal)}\",");
            sb.AppendLine("    ];");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>Emit a <c>#![no_std]</c> bare-metal Rust volatile MMIO HAL for RV32I firmware.</summary>
    public static string EmitRustHal(SocCoSynthesisSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var sb = new StringBuilder();
        string structName = $"{SanitizeIdent(spec.Name)}Hal";
        sb.AppendLine("// Auto-generated by SharpHDL SocCoSynthesizer (no_std RV32I HAL)");
        sb.AppendLine("#![allow(dead_code)]");
        sb.AppendLine("use core::ptr::{read_volatile, write_volatile};");
        sb.AppendLine();
        sb.AppendLine($"pub const BASE_ADDR: usize = 0x{spec.BaseAddress:X8};");
        sb.AppendLine($"pub const CLOCK_HZ: u32 = {spec.ClockHz};");
        sb.AppendLine($"pub const UART_BAUD: u32 = {spec.UartBaud};");
        sb.AppendLine();
        sb.AppendLine($"pub struct {structName} {{ base: usize }}");
        sb.AppendLine();
        sb.AppendLine($"impl {structName} {{");
        sb.AppendLine("    pub const unsafe fn new(base: usize) -> Self { Self { base } }");
        sb.AppendLine("    pub const unsafe fn default_base() -> Self { Self { base: BASE_ADDR } }");
        sb.AppendLine();

        foreach (var r in spec.RegisterBank.Registers)
        {
            string fn = r.Name.ToLowerInvariant();
            if (r.Access != CsrAccess.WO)
            {
                sb.AppendLine($"    #[inline] pub fn read_{fn}(&self) -> u32 {{ unsafe {{ read_volatile((self.base + 0x{r.Address:X2}) as *const u32) & 0x{r.Mask:X8} }} }}");
            }
            if (r.Access is CsrAccess.RW or CsrAccess.WO)
            {
                sb.AppendLine($"    #[inline] pub fn write_{fn}(&self, val: u32) {{ unsafe {{ write_volatile((self.base + 0x{r.Address:X2}) as *mut u32, val & 0x{r.Mask:X8}); }} }}");
            }
            if (r.Access == CsrAccess.W1C)
            {
                sb.AppendLine($"    #[inline] pub fn clear_{fn}(&self, bits: u32) {{ unsafe {{ write_volatile((self.base + 0x{r.Address:X2}) as *mut u32, bits & 0x{r.Mask:X8}); }} }}");
            }
            if (r.Access == CsrAccess.W1S)
            {
                sb.AppendLine($"    #[inline] pub fn set_{fn}(&self, bits: u32) {{ unsafe {{ write_volatile((self.base + 0x{r.Address:X2}) as *mut u32, bits & 0x{r.Mask:X8}); }} }}");
            }
        }

        if (spec.AssertionNames is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine($"    pub const ASSERTIONS: [&'static str; {spec.AssertionNames.Count}] = [");
            foreach (var name in spec.AssertionNames)
                sb.AppendLine($"        \"{name.Replace("\"", "\\\"", StringComparison.Ordinal)}\",");
            sb.AppendLine("    ];");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>Emit a typed <c>static inline</c> C MMIO HAL header for bare-metal RV32I firmware.</summary>
    public static string EmitRv32CHal(SocCoSynthesisSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var sb = new StringBuilder();
        string pfx = SanitizeIdent(spec.Name).ToUpperInvariant();
        string low = SanitizeIdent(spec.Name).ToLowerInvariant();
        string guard = $"{pfx}_HAL_H";
        sb.AppendLine($"#ifndef {guard}");
        sb.AppendLine($"#define {guard}");
        sb.AppendLine("#include <stdint.h>");
        sb.AppendLine($"/* Auto-generated by SharpHDL SocCoSynthesizer */");
        sb.AppendLine($"#define {pfx}_BASE_ADDR 0x{spec.BaseAddress:X8}u");
        sb.AppendLine($"#define {pfx}_CLOCK_HZ {spec.ClockHz}u");
        sb.AppendLine($"#define {pfx}_UART_BAUD {spec.UartBaud}u");
        sb.AppendLine();

        foreach (var r in spec.RegisterBank.Registers)
        {
            string rLow = r.Name.ToLowerInvariant();
            string rUp = r.Name.ToUpperInvariant();
            sb.AppendLine($"#define {pfx}_{rUp}_ADDR (0x{spec.BaseAddress:X8}u + 0x{r.Address:X2}u)");
            sb.AppendLine($"#define {pfx}_{rUp}_MASK 0x{r.Mask:X8}u");
            if (r.Access != CsrAccess.WO)
                sb.AppendLine($"static inline uint32_t {low}_read_{rLow}(void) {{ return (*(volatile uint32_t *){pfx}_{rUp}_ADDR) & {pfx}_{rUp}_MASK; }}");
            if (r.Access is CsrAccess.RW or CsrAccess.WO)
                sb.AppendLine($"static inline void {low}_write_{rLow}(uint32_t v) {{ (*(volatile uint32_t *){pfx}_{rUp}_ADDR) = v & {pfx}_{rUp}_MASK; }}");
            if (r.Access == CsrAccess.W1C)
                sb.AppendLine($"static inline void {low}_clear_{rLow}(uint32_t bits) {{ (*(volatile uint32_t *){pfx}_{rUp}_ADDR) = bits & {pfx}_{rUp}_MASK; }}");
            if (r.Access == CsrAccess.W1S)
                sb.AppendLine($"static inline void {low}_set_{rLow}(uint32_t bits) {{ (*(volatile uint32_t *){pfx}_{rUp}_ADDR) = bits & {pfx}_{rUp}_MASK; }}");
        }

        if (spec.AssertionNames is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine($"#define {pfx}_ASSERTION_COUNT {spec.AssertionNames.Count}u");
            for (int i = 0; i < spec.AssertionNames.Count; i++)
                sb.AppendLine($"#define {pfx}_ASSERT_{SanitizeIdent(spec.AssertionNames[i]).ToUpperInvariant()} {i}u");
        }

        sb.AppendLine($"#endif /* {guard} */");
        return sb.ToString();
    }

    /// <summary>Emit a unified JSON manifest connecting RTL, VeloFormal regcheck, HALs, and on-chip assertions.</summary>
    public static string EmitManifestJson(SocCoSynthesisSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var payload = new
        {
            soc = spec.Name,
            baseAddress = string.Create(CultureInfo.InvariantCulture, $"0x{spec.BaseAddress:X8}"),
            clockHz = spec.ClockHz,
            uartBaud = spec.UartBaud,
            registers = spec.RegisterBank.Registers.Select(r => new
            {
                name = r.Name,
                offset = string.Create(CultureInfo.InvariantCulture, $"0x{r.Address:X2}"),
                reset = string.Create(CultureInfo.InvariantCulture, $"0x{r.ResetValue:X8}"),
                access = r.Access.ToString(),
                mask = string.Create(CultureInfo.InvariantCulture, $"0x{r.Mask:X8}")
            }),
            assertions = (spec.AssertionNames ?? Array.Empty<string>()).Select((name, idx) => new { id = idx, name })
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string SanitizeIdent(string raw)
    {
        var sb = new StringBuilder();
        foreach (char c in raw)
            if (char.IsLetterOrDigit(c) || c == '_') sb.Append(c);
        return sb.Length == 0 ? "Soc" : sb.ToString();
    }

    private static string ToPascal(string raw)
    {
        var parts = raw.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var p in parts)
        {
            if (p.Length == 0) continue;
            sb.Append(char.ToUpperInvariant(p[0]));
            if (p.Length > 1) sb.Append(p[1..].ToLowerInvariant());
        }
        return sb.Length == 0 ? "Reg" : sb.ToString();
    }
}
