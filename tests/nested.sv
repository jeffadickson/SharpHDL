// Independent product oracle with closed-form inner bounds and reset while stalled.
module tb;
  reg clk=0, rst=0, start=0, advance=0;
  reg [31:0] rows, cols;
  wire done, fault;
  wire [31:0] result;
  h_Nested dut(.clk(clk),.rst(rst),.s_start(start),.s_advance(advance),
      .s_arg0(rows),.s_arg1(cols),.s_busy(),.s_done(done),.s_fault(fault),
      .s_timeout(),.s_assertion_failed(),.s_result(result),
      .s_conversion_overflow(),.s_fault_il(),.s_accept());
  task automatic pulse;
    begin #1; clk=1; #1; clk=0; end
  endtask
  task automatic run(input integer r, input integer c, input integer abort_at);
    integer i,j,t;
    reg [31:0] expected;
    begin
      rst=1;advance=0;pulse();rst=0;
      if(done!==0 || fault!==0) $fatal(1,"reset");
      rows=r;cols=c;start=1;advance=1;pulse();start=0;
      rows=0;cols=0;
      expected=32'hfffffff1;
      for(i=0;i<r;i=i+1) begin
        for(j=0;j<c && j<i+3;j=j+1)
          if(j!=i) expected=(expected+i)*(j+3);
        expected=expected*17+i;
      end
      for(t=0;t<6000 && done===0 && t!=abort_at;t=t+1) begin
        advance=(t%5)!=2;
        pulse();
      end
      if(abort_at<0 && (done!==1 || fault!==0 || result!==expected))
        $fatal(1,"nested mismatch r=%d c=%d expected=%h got=%h",r,c,expected,result);
    end
  endtask
  integer k;
  initial begin
    for(k=12;k<76;k=k+9) run(4,7,k);
    run(0,7,-1);run(4,0,-1);run(1,1,-1);run(4,7,-1);run(5,3,-1);
    $display("PASS nested iterative products"); $finish;
  end
endmodule
