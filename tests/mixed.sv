// Check signed fill, masking and restart against SystemVerilog word operations.
module tb;
  reg clk=0,rst=0,start=0,advance=0;
  reg [31:0] x,count,expected;
  wire done,fault;
  wire [31:0] result;
  h_Mixed dut(.clk(clk),.rst(rst),.s_start(start),.s_advance(advance),
    .s_arg0(x),.s_arg1(count),.s_busy(),.s_done(done),.s_fault(fault),
    .s_timeout(),.s_assertion_failed(),.s_result(result),
    .s_conversion_overflow(),.s_fault_il(),.s_accept());
  task automatic pulse;
    begin #1;clk=1;#1;clk=0;end
  endtask
  integer i,t;
  reg signed [31:0] signfill;
  initial begin
    rst=1;pulse();rst=0;
    for(i=0;i<64;i=i+1) begin
      count=i;x=32'h8001f013 ^ (i*32'h45123001);
      signfill=$signed(x) >>> count[4:0];
      expected=((x<<count[4:0])+(x>>count[4:0]))*signfill;
      start=1;advance=1;pulse();start=0;
      for(t=0;t<400 && done===0;t=t+1) begin
        advance=(t%3)!=1;pulse();
      end
      if(done!==1 || fault!==0 || result!==expected)
        $fatal(1,"shift mismatch %d expected %h got %h",i,expected,result);
    end
    $display("PASS mixed 64");$finish;
  end
endmodule
