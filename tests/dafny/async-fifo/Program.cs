using System.Numerics;
using AsyncFifoSpec;
using Dafny;
using SharpHDL.Core.Rtl;
using SharpHDL.RTL;
using SharpHDL.Simulation;

// Option A + Option B end-to-end boundary check:
//   Option A: Dafny emits the verified Gray-code / Cummings Full / Empty HwExpr ASTs,
//             which are translated directly into SharpHDL.Core.Rtl.AsyncFifo -> RTLIL + Verilog.
//   Option B: The compiled Dafny AsyncFifoState oracle is checked against the simulated
//             multi-clock RTL across asymmetric clock ratios and exhaustive pointer spaces.

static ISequence<Rune> DafnyStr(string s) => Sequence<Rune>.UnicodeFromString(s);

static FifoHwExpr TranslateFromDafny(_IHwExpr expr) => expr switch
{
    HwExpr_Var v => new FifoHwExpr.Var(v._name.ToVerbatimString(false)),
    HwExpr_Lit l => new FifoHwExpr.Lit(l._val),
    HwExpr_Xor x => new FifoHwExpr.Xor(TranslateFromDafny(x._left), TranslateFromDafny(x._right)),
    HwExpr_Shr1 s => new FifoHwExpr.Shr1(TranslateFromDafny(s._src)),
    HwExpr_Eq e => new FifoHwExpr.Eq(TranslateFromDafny(e._left), TranslateFromDafny(e._right)),
    _ => throw new NotSupportedException($"Unexpected Dafny HwExpr node: {expr.GetType().Name}")
};

static AsyncFifoEquations EmitVerifiedEquationsFromDafny(int ptrWidth)
{
    var wGrayAst = __default.EmitBinToGray(DafnyStr("w_bin"));
    var rGrayAst = __default.EmitBinToGray(DafnyStr("r_bin"));
    var emptyAst = __default.EmitEmptyExpr(DafnyStr("r_gray"), DafnyStr("w_gray_sync"));
    var fullAst = __default.EmitFullExpr(ptrWidth, DafnyStr("w_gray"), DafnyStr("r_gray_sync"));

    return new AsyncFifoEquations(
        WriteBinToGray: TranslateFromDafny(wGrayAst),
        ReadBinToGray: TranslateFromDafny(rGrayAst),
        EmptyExpr: TranslateFromDafny(emptyAst),
        FullExpr: TranslateFromDafny(fullAst));
}

// 1. Exhaustive combinational check of Dafny-emitted ASTs vs SharpHDL lowering for depths 2, 4, 8, 16.
int exhaustivePairsChecked = 0;
foreach (int depth in new[] { 2, 4, 8, 16 })
{
    int ptrWidth = (int)((BigInteger)(depth - 1)).GetBitLength() + 1;
    int mod = 1 << ptrWidth;
    var eqs = EmitVerifiedEquationsFromDafny(ptrWidth);
    var defaultEqs = AsyncFifoEquations.Default(ptrWidth);
    if (eqs != defaultEqs)
        throw new InvalidOperationException($"Dafny-emitted AST diverged from Default equations for depth {depth}.");

    for (int w = 0; w < mod; w++)
    {
        var g = __default.BinToGray(w);
        var gNext = __default.BinToGray((w + 1) % mod);
        if (__default.PopCount(__default.BitXor(g, gNext)) != 1)
            throw new InvalidOperationException($"Gray unit-distance failed at w={w}, ptrWidth={ptrWidth}.");
        for (int r = 0; r < mod; r++)
        {
            var env = Map<ISequence<Rune>, BigInteger>.FromElements(
                new Pair<ISequence<Rune>, BigInteger>(DafnyStr("w_gray"), __default.BinToGray(w)),
                new Pair<ISequence<Rune>, BigInteger>(DafnyStr("r_gray_sync"), __default.BinToGray(r)),
                new Pair<ISequence<Rune>, BigInteger>(DafnyStr("r_gray"), __default.BinToGray(r)),
                new Pair<ISequence<Rune>, BigInteger>(DafnyStr("w_gray_sync"), __default.BinToGray(w)));

            bool dafnyFull = __default.EvalHw(__default.EmitFullExpr(ptrWidth, DafnyStr("w_gray"), DafnyStr("r_gray_sync")), env) == 1;
            bool mathFull = ((w - r + mod) % mod) == depth;
            if (dafnyFull != mathFull)
                throw new InvalidOperationException($"Full mismatch at depth={depth}, w={w}, r={r}.");

            bool dafnyEmpty = __default.EvalHw(__default.EmitEmptyExpr(DafnyStr("r_gray"), DafnyStr("w_gray_sync")), env) == 1;
            bool mathEmpty = w == r;
            if (dafnyEmpty != mathEmpty)
                throw new InvalidOperationException($"Empty mismatch at depth={depth}, w={w}, r={r}.");

            exhaustivePairsChecked++;
        }
    }
}

// 2. Build a real AsyncFifo DIRECTLY from Dafny's emitted HwExpr ASTs and emit RTLIL + Verilog.
const int fifoDepth = 8;
const int fifoPtrWidth = 4;
var dafnyEquations = EmitVerifiedEquationsFromDafny(fifoPtrWidth);
var dut = new AsyncFifo(width: 8, depth: fifoDepth, wDomain: "wr", rDomain: "rd", syncStages: 2, equations: dafnyEquations);
var design = RtlDesign.Elaborate(dut, name: "DafnyVerifiedAsyncFifo");

string rtlil = RtlilEmitter.Emit(design);
string verilog = MultiDomainVerilogEmitter.Emit(design);
if (!rtlil.Contains("module \\DafnyVerifiedAsyncFifo") || !rtlil.Contains("cell $mem_v2"))
    throw new InvalidOperationException("RTLIL emission missing expected AsyncFifo module/memory.");
if (!verilog.Contains("module DafnyVerifiedAsyncFifo") || !verilog.Contains("w2r_cdc") || !verilog.Contains("r2w_cdc"))
    throw new InvalidOperationException("Verilog emission missing expected AsyncFifo CDC hierarchy.");

// 3. Multi-clock differential simulation across three asymmetric clock regimes,
//    cross-checking every accepted transfer against Dafny's compiled AsyncFifoState oracle.
var regimes = new (string Name, long WritePeriodPs, long ReadPeriodPs, int Count)[]
{
    ("fast-write / slow-read", 10_000, 34_000, 64),
    ("slow-write / fast-read", 34_000, 10_000, 64),
    ("equal-clocks / phase-offset", 10_000, 10_000, 64)
};

foreach (var (regimeName, wPeriod, rPeriod, totalItems) in regimes)
{
    var sim = new AsyncRtlSimulator(design);
    sim.AddClock("wr", wPeriod);
    sim.AddClock("rd", rPeriod, phasePs: wPeriod == rPeriod ? 4_000 : 0);

    var dafnyModel = __default.InitFifo(fifoPtrWidth);
    var received = new List<BigInteger>();
    int written = 0;

    // Writer coroutine on "wr" clock domain.
    sim.AddTestbench(async ctx =>
    {
        while (written < totalItems)
        {
            BigInteger payload = (written * 37 + 11) & 0xFF;
            ctx.Set(dut.WData, payload);
            ctx.Set(dut.WEn, true);
            bool willAccept = ctx.Get(dut.WRdy) == 1;
            await ctx.Tick("wr");
            if (willAccept)
            {
                // Keep Dafny's proven CDC model synchronized with live state and verify acceptance.
                dafnyModel = __default.AdvanceRSyncStep(dafnyModel, dafnyModel.dtor_rPtr);
                dafnyModel = __default.WriteStep(dafnyModel, true, payload);
                if (!__default.ValidFifo(dafnyModel))
                    throw new InvalidOperationException($"Dafny model invariant violated in {regimeName} on write {written}.");
                written++;
            }
        }
        ctx.Set(dut.WEn, false);
    });

    // Reader coroutine on "rd" clock domain.
    sim.AddTestbench(async ctx =>
    {
        while (received.Count < totalItems)
        {
            bool willRead = ctx.Get(dut.RRdy) == 1;
            BigInteger observed = ctx.Get(dut.RData);
            ctx.Set(dut.REn, willRead);
            await ctx.Tick("rd");
            if (willRead)
            {
                dafnyModel = __default.AdvanceWSyncStep(dafnyModel, dafnyModel.dtor_wPtr);
                var step = __default.ReadStep(dafnyModel, true);
                dafnyModel = step.dtor__0;
                var expected = step.dtor__1;
                if (observed != expected)
                    throw new InvalidOperationException(
                        $"[{regimeName}] Read #{received.Count} mismatch: RTL={observed}, Dafny={expected}.");
                received.Add(observed);
            }
        }
        ctx.Set(dut.REn, false);
    });

    sim.Run();

    if (received.Count != totalItems || dafnyModel.dtor_queue.Count != 0)
        throw new InvalidOperationException($"[{regimeName}] Incomplete drain: received={received.Count}, modelQueue={dafnyModel.dtor_queue.Count}.");
}

if (args.Length >= 1 && !string.IsNullOrWhiteSpace(args[0]))
{
    Directory.CreateDirectory(args[0]);
    File.WriteAllText(Path.Combine(args[0], "DafnyVerifiedAsyncFifo.il"), rtlil);
    File.WriteAllText(Path.Combine(args[0], "DafnyVerifiedAsyncFifo.v"), verilog);
    File.WriteAllText(Path.Combine(args[0], "DafnyVerifiedAsyncFifo_tb.v"), """
        `timescale 1ns/1ps
        module DafnyVerifiedAsyncFifo_tb;
          reg wr_clk = 0;
          reg wr_rst = 1;
          reg rd_clk = 0;
          reg rd_rst = 1;
          reg [7:0] w_data = 0;
          reg w_en = 0;
          wire w_rdy;
          wire [7:0] r_data;
          reg r_en = 0;
          wire r_rdy;

          DafnyVerifiedAsyncFifo dut (
            .rd_clk(rd_clk), .rd_rst(rd_rst),
            .wr_clk(wr_clk), .wr_rst(wr_rst),
            .w_data(w_data), .w_en(w_en), .w_rdy(w_rdy),
            .r_data(r_data), .r_en(r_en), .r_rdy(r_rdy)
          );

          always #5 wr_clk = ~wr_clk;   // 100 MHz (10ns period)
          always #17 rd_clk = ~rd_clk;  // ~29.4 MHz (34ns period)

          integer sent = 0;
          integer recv = 0;
          integer expected;

          initial begin
            #40;
            wr_rst = 0;
            rd_rst = 0;
          end

          always @(negedge wr_clk) begin
            if (!wr_rst && sent < 64) begin
              w_data <= (sent * 37 + 11) & 8'hFF;
              w_en <= 1'b1;
            end else begin
              w_en <= 1'b0;
            end
          end

          always @(posedge wr_clk) begin
            if (!wr_rst && w_en && w_rdy) begin
              sent <= sent + 1;
            end
          end

          always @(negedge rd_clk) begin
            if (!rd_rst && recv < 64) begin
              r_en <= r_rdy;
            end else begin
              r_en <= 1'b0;
            end
          end

          always @(posedge rd_clk) begin
            if (!rd_rst && r_en && r_rdy) begin
              expected = (recv * 37 + 11) & 8'hFF;
              if (r_data !== expected[7:0]) begin
                $display("FAIL: recv=%0d expected=%0d got=%0d", recv, expected, r_data);
                $fatal(1);
              end
              recv <= recv + 1;
            end
          end

          initial begin
            #20000;
            if (recv != 64 || sent != 64) begin
              $display("FAIL: timeout sent=%0d recv=%0d", sent, recv);
              $fatal(1);
            end
            $display("PASS: Icarus Verilog multi-clock CDC AsyncFIFO verified 64/64 bytes.");
            $finish;
          end
        endmodule
        """);
}

Console.WriteLine(
    $"PASS: Dafny-verified AsyncFifo emitted RTLIL ({rtlil.Length} chars) & Verilog ({verilog.Length} chars), " +
    $"checked {exhaustivePairsChecked} exhaustive (w,r) pointer pairs, and verified {regimes.Length} multi-clock CDC simulation regimes against Dafny's compiled oracle.");
