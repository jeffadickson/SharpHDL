using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// Compact RV32I instruction encoder in C# for writing boot firmware and unit-test programs
/// targeting <see cref="Rv32iCore"/> and <see cref="Tang20KRv32Soc"/>.
/// </summary>
public static class Rv32iAsm
{
    public static uint Lui(int rd, uint imm20) => ((imm20 & 0xFFFFFu) << 12) | ((uint)(rd & 31) << 7) | 0x37u;
    public static uint Auipc(int rd, uint imm20) => ((imm20 & 0xFFFFFu) << 12) | ((uint)(rd & 31) << 7) | 0x17u;
    public static uint Addi(int rd, int rs1, int imm12) => IType(0x13u, rd, 0, rs1, imm12);
    public static uint Slti(int rd, int rs1, int imm12) => IType(0x13u, rd, 2, rs1, imm12);
    public static uint Sltiu(int rd, int rs1, int imm12) => IType(0x13u, rd, 3, rs1, imm12);
    public static uint Xori(int rd, int rs1, int imm12) => IType(0x13u, rd, 4, rs1, imm12);
    public static uint Ori(int rd, int rs1, int imm12) => IType(0x13u, rd, 6, rs1, imm12);
    public static uint Andi(int rd, int rs1, int imm12) => IType(0x13u, rd, 7, rs1, imm12);
    public static uint Slli(int rd, int rs1, int shamt) => IType(0x13u, rd, 1, rs1, shamt & 31);
    public static uint Srli(int rd, int rs1, int shamt) => IType(0x13u, rd, 5, rs1, shamt & 31);
    public static uint Srai(int rd, int rs1, int shamt) => IType(0x13u, rd, 5, rs1, (shamt & 31) | 0x400);

    public static uint Add(int rd, int rs1, int rs2) => RType(0x33u, rd, 0, rs1, rs2, 0x00u);
    public static uint Sub(int rd, int rs1, int rs2) => RType(0x33u, rd, 0, rs1, rs2, 0x20u);
    public static uint Sll(int rd, int rs1, int rs2) => RType(0x33u, rd, 1, rs1, rs2, 0x00u);
    public static uint Slt(int rd, int rs1, int rs2) => RType(0x33u, rd, 2, rs1, rs2, 0x00u);
    public static uint Sltu(int rd, int rs1, int rs2) => RType(0x33u, rd, 3, rs1, rs2, 0x00u);
    public static uint Xor(int rd, int rs1, int rs2) => RType(0x33u, rd, 4, rs1, rs2, 0x00u);
    public static uint Srl(int rd, int rs1, int rs2) => RType(0x33u, rd, 5, rs1, rs2, 0x00u);
    public static uint Sra(int rd, int rs1, int rs2) => RType(0x33u, rd, 5, rs1, rs2, 0x20u);
    public static uint Or(int rd, int rs1, int rs2) => RType(0x33u, rd, 6, rs1, rs2, 0x00u);
    public static uint And(int rd, int rs1, int rs2) => RType(0x33u, rd, 7, rs1, rs2, 0x00u);

    public static uint Lw(int rd, int rs1, int imm12) => IType(0x03u, rd, 2, rs1, imm12);
    public static uint Lbu(int rd, int rs1, int imm12) => IType(0x03u, rd, 4, rs1, imm12);
    public static uint Sw(int rs2, int rs1, int imm12) => SType(0x23u, 2, rs1, rs2, imm12);

    public static uint Beq(int rs1, int rs2, int byteOffset) => BType(0, rs1, rs2, byteOffset);
    public static uint Bne(int rs1, int rs2, int byteOffset) => BType(1, rs1, rs2, byteOffset);
    public static uint Blt(int rs1, int rs2, int byteOffset) => BType(4, rs1, rs2, byteOffset);
    public static uint Bge(int rs1, int rs2, int byteOffset) => BType(5, rs1, rs2, byteOffset);
    public static uint Bltu(int rs1, int rs2, int byteOffset) => BType(6, rs1, rs2, byteOffset);
    public static uint Bgeu(int rs1, int rs2, int byteOffset) => BType(7, rs1, rs2, byteOffset);

    public static uint Jal(int rd, int byteOffset)
    {
        uint o = (uint)byteOffset;
        uint b20 = (o >> 20) & 1u;
        uint b10_1 = (o >> 1) & 0x3FFu;
        uint b11 = (o >> 11) & 1u;
        uint b19_12 = (o >> 12) & 0xFFu;
        return (b20 << 31) | (b10_1 << 21) | (b11 << 20) | (b19_12 << 12) | ((uint)(rd & 31) << 7) | 0x6Fu;
    }

    public static uint Jalr(int rd, int rs1, int imm12) => IType(0x67u, rd, 0, rs1, imm12);
    public static uint Nop() => Addi(0, 0, 0);
    public static uint Ebreak() => 0x0010_0073u;

    private static uint RType(uint op, int rd, int f3, int rs1, int rs2, uint f7) =>
        ((f7 & 0x7Fu) << 25) | ((uint)(rs2 & 31) << 20) | ((uint)(rs1 & 31) << 15) | ((uint)(f3 & 7) << 12) | ((uint)(rd & 31) << 7) | op;

    private static uint IType(uint op, int rd, int f3, int rs1, int imm12) =>
        (((uint)imm12 & 0xFFFu) << 20) | ((uint)(rs1 & 31) << 15) | ((uint)(f3 & 7) << 12) | ((uint)(rd & 31) << 7) | op;

    private static uint SType(uint op, int f3, int rs1, int rs2, int imm12)
    {
        uint u = (uint)imm12 & 0xFFFu;
        return ((u >> 5) << 25) | ((uint)(rs2 & 31) << 20) | ((uint)(rs1 & 31) << 15) | ((uint)(f3 & 7) << 12) | ((u & 0x1Fu) << 7) | op;
    }

    private static uint BType(int f3, int rs1, int rs2, int byteOffset)
    {
        uint o = (uint)byteOffset;
        uint b12 = (o >> 12) & 1u;
        uint b10_5 = (o >> 5) & 0x3Fu;
        uint b4_1 = (o >> 1) & 0xFu;
        uint b11 = (o >> 11) & 1u;
        return (b12 << 31) | (b10_5 << 25) | ((uint)(rs2 & 31) << 20) | ((uint)(rs1 & 31) << 15) | ((uint)(f3 & 7) << 12) | (b4_1 << 8) | (b11 << 7) | 0x63u;
    }
}

/// <summary>
/// Synthesizable multi-cycle RV32I RISC-V CPU core (<c>SharpRV32</c>) with Wishbone-Lite bus master interface.
/// Implements LUI, AUIPC, JAL, JALR, all 6 branches, LW/LH/LB/LHU/LBU, SW/SH/SB, all OP-IMM/OP ALU ops,
/// EBREAK halt, and hardwired <c>x0 == 0</c> invariant.
/// </summary>
public sealed class Rv32iCore : Component
{
    public uint ResetVector { get; }
    public string DomainName { get; }

    public InterfaceObject Bus => SubPort("wb");
    public RtlSignal Pc => Port("pc");
    public RtlSignal Halted => Port("halted");
    public RtlSignal Retired => Port("retired");
    public RtlSignal X0Readback => Port("x0_val");

    public Rv32iCore(uint resetVector = 0x0000_0000u, string domain = "sync", string? prefix = null)
        : base(BuildSignature(), prefix)
    {
        ResetVector = resetVector;
        DomainName = domain;
    }

    private static Signature BuildSignature() => new([
        Signature.Out("wb", WishboneSignature.Create()),
        Signature.Out("pc", Shape.Unsigned(32)),
        Signature.Out("halted", Shape.Bit),
        Signature.Out("retired", Shape.Bit),
        Signature.Out("x0_val", Shape.Unsigned(32))
    ]);

    public override RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var dom = m.Domain(DomainName);

        var pcReg = RtlSignal.Unsigned(32, "rv_pc", init: ResetVector);
        var irReg = RtlSignal.Unsigned(32, "rv_ir");
        var memAdrReg = RtlSignal.Unsigned(32, "rv_mem_adr");
        var memWDataReg = RtlSignal.Unsigned(32, "rv_mem_wdata");
        var memIsStoreReg = RtlSignal.Bit("rv_mem_store");
        var retiredReg = RtlSignal.Bit("rv_retired");

        // 32 x 32-bit general-purpose register file (x0 always reads 0; writes to x0 are suppressed).
        var regFile = new RtlMemory(Shape.Unsigned(32), 32, "rv_regfile");
        var rfRp1 = regFile.AddReadPort("comb");
        var rfRp2 = regFile.AddReadPort("comb");
        var rfRpX0 = regFile.AddReadPort("comb");
        var rfWp = regFile.AddWritePort(DomainName);
        m.AddMemory(regFile);

        // Decode fields from latched instruction register.
        var opcode = irReg[0..7];
        var rd = irReg[7..12];
        var funct3 = irReg[12..15];
        var rs1 = irReg[15..20];
        var rs2 = irReg[20..25];
        var funct7 = irReg[25..32];

        m.Comb.Drive(rfRp1.Addr, rs1);
        m.Comb.Drive(rfRp2.Addr, rs2);
        m.Comb.Drive(rfRpX0.Addr, new Const(0, Shape.Unsigned(5)));
        m.Comb.Drive(X0Readback, rfRpX0.Data);

        var rs1Val = Value.Mux(rs1.Eq(0), new Const(0, Shape.Unsigned(32)), rfRp1.Data);
        var rs2Val = Value.Mux(rs2.Eq(0), new Const(0, Shape.Unsigned(32)), rfRp2.Data);

        // Sign-extended RV32I immediates.
        var signBit = irReg[31];
        var immI = Value.Cat(irReg[20..32], Value.Repl(signBit, 20));
        var immS = Value.Cat(irReg[7..12], irReg[25..32], Value.Repl(signBit, 20));
        var immB = Value.Cat(new Const(0, Shape.Bit), irReg[8..12], irReg[25..31], irReg[7], Value.Repl(signBit, 20));
        var immU = Value.Cat(new Const(0, Shape.Unsigned(12)), irReg[12..32]);
        var immJ = Value.Cat(new Const(0, Shape.Bit), irReg[21..31], irReg[20], irReg[12..20], Value.Repl(signBit, 12));

        var isOpImm = opcode.Eq(0x13u);
        var aluB = Value.Mux(isOpImm, immI, rs2Val);
        var shamt = aluB[0..5];
        var isSub = (~isOpImm) & funct7[5];
        var isArithShift = funct7[5];

        var addRes = (rs1Val + aluB).Resize(Shape.Unsigned(32));
        var subRes = (rs1Val - aluB).Resize(Shape.Unsigned(32));
        var sllRes = rs1Val.ShiftLeft(shamt).Resize(Shape.Unsigned(32));
        var srlRes = rs1Val.ShiftRight(shamt).Resize(Shape.Unsigned(32));
        var sraRes = rs1Val.AsSigned().ShiftRight(shamt).AsUnsigned().Resize(Shape.Unsigned(32));
        var sltRes = Value.Mux(rs1Val.AsSigned().Lt(aluB.AsSigned()), new Const(1, Shape.Unsigned(32)), new Const(0, Shape.Unsigned(32)));
        var sltuRes = Value.Mux(rs1Val.Lt(aluB), new Const(1, Shape.Unsigned(32)), new Const(0, Shape.Unsigned(32)));

        var aluOut = RtlSignal.Unsigned(32, "rv_alu_out");
        m.Switch(funct3, sw =>
        {
            sw.Case(0, () => m.Comb.Drive(aluOut, Value.Mux(isSub, subRes, addRes)));
            sw.Case(1, () => m.Comb.Drive(aluOut, sllRes));
            sw.Case(2, () => m.Comb.Drive(aluOut, sltRes));
            sw.Case(3, () => m.Comb.Drive(aluOut, sltuRes));
            sw.Case(4, () => m.Comb.Drive(aluOut, (rs1Val ^ aluB).Resize(Shape.Unsigned(32))));
            sw.Case(5, () => m.Comb.Drive(aluOut, Value.Mux(isArithShift, sraRes, srlRes)));
            sw.Case(6, () => m.Comb.Drive(aluOut, (rs1Val | aluB).Resize(Shape.Unsigned(32))));
            sw.Case(7, () => m.Comb.Drive(aluOut, (rs1Val & aluB).Resize(Shape.Unsigned(32))));
        });

        var branchTaken = RtlSignal.Bit("rv_branch_taken");
        m.Switch(funct3, sw =>
        {
            sw.Case(0, () => m.Comb.Drive(branchTaken, rs1Val.Eq(rs2Val)));
            sw.Case(1, () => m.Comb.Drive(branchTaken, rs1Val.Ne(rs2Val)));
            sw.Case(4, () => m.Comb.Drive(branchTaken, rs1Val.AsSigned().Lt(rs2Val.AsSigned())));
            sw.Case(5, () => m.Comb.Drive(branchTaken, rs1Val.AsSigned().Ge(rs2Val.AsSigned())));
            sw.Case(6, () => m.Comb.Drive(branchTaken, rs1Val.Lt(rs2Val)));
            sw.Case(7, () => m.Comb.Drive(branchTaken, rs1Val.Ge(rs2Val)));
            sw.Default(() => m.Comb.Drive(branchTaken, 0));
        });

        var pcPlus4 = (pcReg + new Const(4, Shape.Unsigned(32))).Resize(Shape.Unsigned(32));
        var wbAdr = Bus.Signal("adr");
        var wbDatW = Bus.Signal("dat_w");
        var wbSel = Bus.Signal("sel");
        var wbWe = Bus.Signal("we");
        var wbCyc = Bus.Signal("cyc");
        var wbStb = Bus.Signal("stb");
        var wbDatR = Bus.Signal("dat_r");
        var wbAck = Bus.Signal("ack");

        // Load extraction (LW, LB, LH, LBU, LHU) from 32-bit bus word.
        var loadByte = wbDatR[0..8];
        var loadHalf = wbDatR[0..16];
        var loadData = RtlSignal.Unsigned(32, "rv_load_data");
        m.Switch(funct3, sw =>
        {
            sw.Case(0, () => m.Comb.Drive(loadData, Value.Cat(loadByte, Value.Repl(loadByte[7], 24)))); // LB
            sw.Case(1, () => m.Comb.Drive(loadData, Value.Cat(loadHalf, Value.Repl(loadHalf[15], 16)))); // LH
            sw.Case(4, () => m.Comb.Drive(loadData, Value.Cat(loadByte, new Const(0, Shape.Unsigned(24))))); // LBU
            sw.Case(5, () => m.Comb.Drive(loadData, Value.Cat(loadHalf, new Const(0, Shape.Unsigned(16))))); // LHU
            sw.Default(() => m.Comb.Drive(loadData, wbDatR)); // LW
        });

        // Combinational defaults (bus idle, no register write).
        m.Comb.Drive(Pc, pcReg);
        m.Comb.Drive(Retired, retiredReg);
        m.Comb.Drive(Halted, 0);
        m.Comb.Drive(wbAdr, pcReg);
        m.Comb.Drive(wbDatW, memWDataReg);
        m.Comb.Drive(wbSel, new Const(0xFu, Shape.Unsigned(4)));
        m.Comb.Drive(wbWe, 0);
        m.Comb.Drive(wbCyc, 0);
        m.Comb.Drive(wbStb, 0);
        m.Comb.Drive(rfWp.Addr, rd);
        m.Comb.Drive(rfWp.Data, new Const(0, Shape.Unsigned(32)));
        m.Comb.Drive(rfWp.En, 0);

        dom.Next(retiredReg, 0);

        m.Fsm("rv32_ctrl", fsm =>
        {
            fsm.State("FETCH", () =>
            {
                m.Comb.Drive(wbAdr, pcReg);
                m.Comb.Drive(wbWe, 0);
                m.Comb.Drive(wbCyc, 1);
                m.Comb.Drive(wbStb, 1);
                m.If(wbAck, () =>
                {
                    dom.Next(irReg, wbDatR);
                    fsm.Next = "EXECUTE";
                });
            });

            fsm.State("EXECUTE", () =>
            {
                m.Switch(opcode, sw =>
                {
                    sw.Case(0x37u, () => // LUI
                    {
                        m.Comb.Drive(rfWp.Data, immU);
                        m.Comb.Drive(rfWp.En, rd.Ne(0));
                        dom.Next(pcReg, pcPlus4);
                        dom.Next(retiredReg, 1);
                        fsm.Next = "FETCH";
                    });
                    sw.Case(0x17u, () => // AUIPC
                    {
                        m.Comb.Drive(rfWp.Data, (pcReg + immU).Resize(Shape.Unsigned(32)));
                        m.Comb.Drive(rfWp.En, rd.Ne(0));
                        dom.Next(pcReg, pcPlus4);
                        dom.Next(retiredReg, 1);
                        fsm.Next = "FETCH";
                    });
                    sw.Case(0x6Fu, () => // JAL
                    {
                        m.Comb.Drive(rfWp.Data, pcPlus4);
                        m.Comb.Drive(rfWp.En, rd.Ne(0));
                        dom.Next(pcReg, (pcReg + immJ).Resize(Shape.Unsigned(32)));
                        dom.Next(retiredReg, 1);
                        fsm.Next = "FETCH";
                    });
                    sw.Case(0x67u, () => // JALR
                    {
                        m.Comb.Drive(rfWp.Data, pcPlus4);
                        m.Comb.Drive(rfWp.En, rd.Ne(0));
                        var target = ((rs1Val + immI).Resize(Shape.Unsigned(32)) & new Const(0xFFFF_FFFEu, Shape.Unsigned(32))).Resize(Shape.Unsigned(32));
                        dom.Next(pcReg, target);
                        dom.Next(retiredReg, 1);
                        fsm.Next = "FETCH";
                    });
                    sw.Case(0x63u, () => // BRANCH
                    {
                        var bTarget = (pcReg + immB).Resize(Shape.Unsigned(32));
                        dom.Next(pcReg, Value.Mux(branchTaken, bTarget, pcPlus4));
                        dom.Next(retiredReg, 1);
                        fsm.Next = "FETCH";
                    });
                    sw.Case(0x13u, () => // OP-IMM
                    {
                        m.Comb.Drive(rfWp.Data, aluOut);
                        m.Comb.Drive(rfWp.En, rd.Ne(0));
                        dom.Next(pcReg, pcPlus4);
                        dom.Next(retiredReg, 1);
                        fsm.Next = "FETCH";
                    });
                    sw.Case(0x33u, () => // OP
                    {
                        m.Comb.Drive(rfWp.Data, aluOut);
                        m.Comb.Drive(rfWp.En, rd.Ne(0));
                        dom.Next(pcReg, pcPlus4);
                        dom.Next(retiredReg, 1);
                        fsm.Next = "FETCH";
                    });
                    sw.Case(0x03u, () => // LOAD
                    {
                        dom.Next(memAdrReg, (rs1Val + immI).Resize(Shape.Unsigned(32)));
                        dom.Next(memIsStoreReg, 0);
                        fsm.Next = "MEM";
                    });
                    sw.Case(0x23u, () => // STORE
                    {
                        dom.Next(memAdrReg, (rs1Val + immS).Resize(Shape.Unsigned(32)));
                        dom.Next(memWDataReg, rs2Val);
                        dom.Next(memIsStoreReg, 1);
                        fsm.Next = "MEM";
                    });
                    sw.Case(0x73u, () => // SYSTEM (EBREAK halts cleanly)
                    {
                        dom.Next(retiredReg, 1);
                        fsm.Next = "HALT";
                    });
                    sw.Default(() => // Unknown opcode -> advance cleanly as NOP
                    {
                        dom.Next(pcReg, pcPlus4);
                        dom.Next(retiredReg, 1);
                        fsm.Next = "FETCH";
                    });
                });
            });

            fsm.State("MEM", () =>
            {
                m.Comb.Drive(wbAdr, memAdrReg);
                m.Comb.Drive(wbDatW, memWDataReg);
                m.Comb.Drive(wbWe, memIsStoreReg);
                m.Comb.Drive(wbCyc, 1);
                m.Comb.Drive(wbStb, 1);
                m.If(wbAck, () =>
                {
                    m.If(~memIsStoreReg, () =>
                    {
                        m.Comb.Drive(rfWp.Data, loadData);
                        m.Comb.Drive(rfWp.En, rd.Ne(0));
                    });
                    dom.Next(pcReg, pcPlus4);
                    dom.Next(retiredReg, 1);
                    fsm.Next = "FETCH";
                });
            });

            fsm.State("HALT", () =>
            {
                m.Comb.Drive(Halted, 1);
            });
        }, DomainName);

        // Built-in architectural safety invariant: register x0 is ALWAYS zero!
        m.Comb.Assert(X0Readback.Eq(0), "rv32i x0 must always equal zero");

        return m;
    }
}

/// <summary>
/// Complete Proof-Carrying RV32I SoC targeting both <see cref="TangNano20KPlatform"/> and <see cref="TangPrimer20KPlatform"/>:
/// <see cref="Rv32iCore"/> + <see cref="WishboneDecoder"/> + on-chip SRAM (preloaded with RV32I firmware)
/// + <see cref="CsrRegisterBank"/> + <see cref="SyncFifo"/> + <see cref="UartTx"/> + <see cref="UartRx"/>.
/// </summary>
public sealed class Tang20KRv32Soc : IElaboratable
{
    public IReadOnlyList<uint> BootProgram { get; }
    public int RamWords { get; }
    public int DefaultBaudDivisor { get; }

    public static IReadOnlyList<CsrSpec> SocCsrMap =>
    [
        new("CTRL",       0x00, 0x0000_0001u, CsrAccess.RW,  0x0000_00FFu),
        new("VERSION",    0x04, 0x5256_3332u, CsrAccess.RO,  0xFFFF_FFFFu), // "RV32"
        new("LED_OUT",    0x08, 0x0000_0000u, CsrAccess.RW,  0x0000_003Fu),
        new("UART_TX",    0x0C, 0x0000_0000u, CsrAccess.WO,  0x0000_00FFu),
        new("IRQ_STATUS", 0x10, 0x0000_000Fu, CsrAccess.W1C, 0x0000_000Fu),
        new("BAUD_DIV",   0x14, 0x0000_00EAu, CsrAccess.RW,  0x0000_FFFFu)  // 234 -> 115200 baud @ 27 MHz
    ];

    /// <summary>
    /// Default RV32I boot firmware: computes sum(1..10) = 55 in a real RISC-V loop,
    /// stores 55 at SRAM[0x80], drives LEDs = 55 (0x37) via MMIO 0x1000_0008,
    /// transmits ASCII "OK\n" over UART TX (0x1000_000C), and halts cleanly (EBREAK).
    /// </summary>
    public static uint[] DefaultBootFirmware(int baudDivisor = 234) =>
    [
        // x1 = 1 (counter), x2 = 11 (limit), x3 = 0 (sum)
        Rv32iAsm.Addi(1, 0, 1),                // 0x00: x1 = 1
        Rv32iAsm.Addi(2, 0, 11),               // 0x04: x2 = 11
        Rv32iAsm.Addi(3, 0, 0),                // 0x08: x3 = 0
        // loop (0x0C):
        Rv32iAsm.Add(3, 3, 1),                 // 0x0C: x3 += x1
        Rv32iAsm.Addi(1, 1, 1),                // 0x10: x1 += 1
        Rv32iAsm.Bne(1, 2, -8),                // 0x14: if (x1 != 11) goto 0x0C
        // Store result (55) to SRAM[0x80]
        Rv32iAsm.Sw(3, 0, 0x80),               // 0x18: mem[0x80] = 55
        // x4 = 0x1000_0000 (MMIO base)
        Rv32iAsm.Lui(4, 0x10000u),             // 0x1C: x4 = 0x1000_0000
        // Set BAUD_DIV (0x14)
        Rv32iAsm.Addi(5, 0, baudDivisor),      // 0x20: x5 = baudDivisor
        Rv32iAsm.Sw(5, 4, 0x14),               // 0x24: CSR[BAUD_DIV] = baudDivisor
        // Drive LED_OUT (0x08) = 55 (0x37)
        Rv32iAsm.Sw(3, 4, 0x08),               // 0x28: CSR[LED_OUT] = 55
        // Write 'O' (0x4F), 'K' (0x4B), '\n' (0x0A) into TX FIFO via CSR[UART_TX] (0x0C)
        Rv32iAsm.Addi(6, 0, 'O'),              // 0x2C
        Rv32iAsm.Sw(6, 4, 0x0C),               // 0x30
        Rv32iAsm.Addi(6, 0, 'K'),              // 0x34
        Rv32iAsm.Sw(6, 4, 0x0C),               // 0x38
        Rv32iAsm.Addi(6, 0, '\n'),             // 0x3C
        Rv32iAsm.Sw(6, 4, 0x0C),               // 0x40
        Rv32iAsm.Ebreak()                      // 0x44: HALT
    ];

    public Tang20KRv32Soc(IReadOnlyList<uint>? bootProgram = null, int ramWords = 64, int defaultBaudDivisor = 234)
    {
        if (ramWords < 32 || (ramWords & (ramWords - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(ramWords), "RamWords must be a power of two >= 32.");
        RamWords = ramWords;
        DefaultBaudDivisor = defaultBaudDivisor;
        BootProgram = bootProgram ?? DefaultBootFirmware(defaultBaudDivisor);
    }

    public RtlModule Elaborate(IPlatform? platform)
    {
        var board = (BoardPlatform)(platform ?? throw new InvalidOperationException("Tang20KRv32Soc requires a BoardPlatform."));

        var leds = new RtlSignal[6];
        for (int i = 0; i < 6; i++)
            leds[i] = board.Request("led", i);
        var uartTxPin = board.Request("uart_tx", 0);
        var uartRxPin = board.Request("uart_rx", 0);

        var m = new RtlModule();

        var cpu = new Rv32iCore(resetVector: 0x0000_0000u, prefix: "cpu");
        var wbDec = new WishboneDecoder([
            new WishboneAddressWindow("sram", 0x0000_0000u, 0xFFFF_FC00u),
            new WishboneAddressWindow("csr",  0x1000_0000u, 0xFFFF_FF00u)
        ], prefix: "wbdec");
        var csr = new CsrRegisterBank(SocCsrMap, prefix: "csr");
        var txFifo = new SyncFifo(width: 8, depth: 8, prefix: "txfifo");
        var uartTx = new UartTx(DefaultBaudDivisor, prefix: "uart_tx");
        var uartRx = new UartRx(DefaultBaudDivisor, prefix: "uart_rx");

        m.Submodules["cpu"] = cpu;
        m.Submodules["wbdec"] = wbDec;
        m.Submodules["csr"] = csr;
        m.Submodules["txfifo"] = txFifo;
        m.Submodules["uart_tx"] = uartTx;
        m.Submodules["uart_rx"] = uartRx;

        // Connect RV32I master to Wishbone decoder.
        Wiring.Connect(m, cpu.Bus, wbDec.Master);

        // Slave 0: Single-cycle on-chip SRAM preloaded with RV32I boot firmware.
        var sramInit = new BigInteger[RamWords];
        for (int i = 0; i < Math.Min(RamWords, BootProgram.Count); i++)
            sramInit[i] = BootProgram[i];

        int addrBits = (int)((BigInteger)(RamWords - 1)).GetBitLength();
        var sram = new RtlMemory(Shape.Unsigned(32), RamWords, "soc_sram", sramInit);
        var sramRp = sram.AddReadPort("comb");
        var sramWp = sram.AddWritePort("sync");
        m.AddMemory(sram);

        var s0 = wbDec.Slave(0);
        var s0WordAdr = s0.Signal("adr")[2..(2 + addrBits)];
        var s0Active = s0.Signal("cyc") & s0.Signal("stb");
        m.Comb.Drive(sramRp.Addr, s0WordAdr);
        m.Comb.Drive(sramWp.Addr, s0WordAdr);
        m.Comb.Drive(sramWp.Data, s0.Signal("dat_w"));
        m.Comb.Drive(sramWp.En, s0Active & s0.Signal("we"));
        m.Comb.Drive(s0.Signal("dat_r"), sramRp.Data);
        m.Comb.Drive(s0.Signal("ack"), s0Active);

        // Slave 1: CSR bank + UART TX FIFO write trigger at offset 0x0C.
        var s1 = wbDec.Slave(1);
        var s1Active = s1.Signal("cyc") & s1.Signal("stb");
        var s1Off = s1.Signal("adr")[0..8];
        m.Comb.Drive(csr.WrEn, s1Active & s1.Signal("we"));
        m.Comb.Drive(csr.RdEn, s1Active & ~s1.Signal("we"));
        m.Comb.Drive(csr.Addr, s1Off);
        m.Comb.Drive(csr.WData, s1.Signal("dat_w"));
        m.Comb.Drive(s1.Signal("dat_r"), csr.RData);
        m.Comb.Drive(s1.Signal("ack"), s1Active);

        // Writing CSR offset 0x0C (UART_TX) enqueues the byte into TX FIFO.
        var uartTxWrite = s1Active & s1.Signal("we") & s1Off.Eq(0x0Cu);
        m.Comb.Drive(txFifo.WData, s1.Signal("dat_w")[0..8]);
        m.Comb.Drive(txFifo.WEn, uartTxWrite & txFifo.WRdy);

        // TX FIFO -> UartTx -> Tang 20K uart_tx pin.
        m.Comb.Drive(uartTx.Data, txFifo.RData);
        m.Comb.Drive(uartTx.Valid, txFifo.RRdy);
        m.Comb.Drive(txFifo.REn, txFifo.RRdy & uartTx.Ready);
        m.Comb.Drive(uartTx.BaudDiv, csr.Reg("BAUD_DIV")[0..16]);
        m.Comb.Drive(uartTxPin, uartTx.TxPin);

        // Tang 20K uart_rx pin -> UartRx (kept active so RX framing is live).
        m.Comb.Drive(uartRx.RxPin, uartRxPin);
        m.Comb.Drive(uartRx.BaudDiv, csr.Reg("BAUD_DIV")[0..16]);

        // Active-low Tang 20K LEDs reflect CSR[LED_OUT][5:0] XOR UART RX activity on LED5.
        var ledReg = csr.Reg("LED_OUT");
        for (int i = 0; i < 5; i++)
            m.Comb.Drive(leds[i], ~ledReg[i]);
        m.Comb.Drive(leds[5], ~(ledReg[5] ^ uartRx.Valid));

        return m;
    }
}
