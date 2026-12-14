// Independent sequential oracle. Replay twice to observe RAM retention across reset.
module tb;
  reg clk = 0, rst = 1, advance = 0;
  wire [7:0] fir, update;
  wire fd, ud;
  h_FirLoop f(clk,rst,advance,fir,fd);
  h_UpdateLoop u(clk,rst,advance,update,ud);
  reg [7:0] a [0:3];
  reg [7:0] expected;
  integer epoch, i, index_word, ticks;
  task automatic pulse;
    begin #1; clk = 1; #1; clk = 0; end
  endtask
  initial begin
    a[0]=255; a[1]=3; a[2]=5; a[3]=7;
    for (epoch=0; epoch<2; epoch=epoch+1) begin
      rst=1; pulse(); rst=0;
      expected=0;
      for (i=0; i<4; i=i+1) begin
        index_word = i == 1 ? 0 : 1;
        expected = expected + a[index_word] * a[i];
        a[index_word] = expected;
      end
      for (ticks=0; ticks<150 && !(fd && ud); ticks=ticks+1) begin
        advance = ticks % 3 != 1;
        pulse();
      end
      // 3*2 + 255*4 + 3*9 + 3*11 = 1086 mod 256.
      if (fd !== 1 || ud !== 1 || fir !== 8'd62 || update !== expected)
        $fatal(1,"epoch %d: FIR %d update %d expected %d",epoch,fir,update,expected);
      for (i=0; i<4; i=i+1)
        if (u.mem_data_ram[i] !== a[i]) $fatal(1,"memory mismatch at %d",i);
      $display("PASS epoch %d ticks %d",epoch,ticks);
    end
    $finish;
  end
endmodule
