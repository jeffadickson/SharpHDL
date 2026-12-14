// Replay the dynamic CIL kernel from tests/emit-dynamic-loop.fsx.
// Count enabled execution edges independently of the acceptance edge.
module tb;
  reg clk=0, rst=1, start=0, advance=0;
  reg [31:0] addr, count;
  wire d_done,b_done,d_fault,b_fault,d_accept,b_accept;
  wire [31:0] d_result,b_result,d_il,b_il;
  h_Direct d(clk,rst,start,advance,addr,count,,d_done,d_fault,,,d_result,,d_il,d_accept);
  h_Buffered b(clk,rst,start,advance,addr,count,,b_done,b_fault,,,b_result,,b_il,b_accept);
  reg [31:0] words [0:2];
  task automatic pulse;
    begin #1; clk=1; #1; clk=0; end
  endtask
  task automatic run(input reg [31:0] first, input integer length);
    integer i,ticks,dc,bc,loads;
    reg [31:0] sum,index_word;
    reg fault;
    begin
      sum=0; fault=0; loads=0;
      for(i=0;i<length && !fault;i=i+1) begin
        index_word=first+i;
        if(index_word>=3) fault=1;
        else begin
          sum=sum+words[index_word]; words[index_word]=sum+1; loads=loads+1;
        end
      end
      addr=first; count=length; start=1; advance=0; pulse();
      if({d_accept,b_accept}!==2'b00) $fatal(1,"accepted while stalled");
      advance=1; #1;
      if({d_accept,b_accept}!==2'b11) $fatal(1,"not ready");
      pulse(); start=0; dc=0; bc=0;
      for(ticks=0;ticks<500 && !(d_done && b_done);ticks=ticks+1) begin
        advance=(ticks%3)!=1;
        if(advance && !d_done) dc=dc+1;
        if(advance && !b_done) bc=bc+1;
        pulse();
      end
      if({d_done,b_done}!==2'b11 || bc-dc!=loads) $fatal(1,"unexpected latency");
      if(d_fault!==fault || b_fault!==fault || d_il!==b_il ||
         (fault && d_il===0) || (!fault && d_il!==0)) $fatal(1,"fault mismatch");
      if(!fault && (d_result!==sum || b_result!==sum)) $fatal(1,"result mismatch");
      for(i=0;i<3;i=i+1)
        if(d.mem_data[i]!==words[i] || b.mem_data[i]!==words[i]) $fatal(1,"store mismatch");
      $display("PASS start=%h length=%0d direct=%0d buffered=%0d fault_il=%0d",first,length,dc,bc,d_il);
    end
  endtask
  initial begin
    words[0]=5; words[1]=7; words[2]=11;
    pulse(); rst=0;
    run(0,0); run(0,1); run(0,2); run(0,3);
    run(1,3); run('1,1); run(0,3);
    $finish;
  end
endmodule
