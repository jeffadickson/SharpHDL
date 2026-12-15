// Scoreboard at the physical port. A reset cancels the current store,
// preserving words already retired in previous enabled cycles.
module tb;
  reg clk=0,rst=0,advance=0,start=0;
  reg [31:0] count,words[0:8],seed=261214;
  wire done,fault;
  wire [31:0] result,fault_il;
`ifdef SERIAL
  localparam integer DEPTH=35,II=32;
  h_Serial dut(clk,rst,start,advance,count,,done,,fault,,,,fault_il,result);
`else
  localparam integer DEPTH=8,II=2;
  h_Update dut(clk,rst,start,advance,count,,done,,fault,,,,fault_il,result);
`endif
  task automatic pulse;
    begin #1;clk=1;#1;clk=0;end
  endtask
  task automatic run(input integer length,input integer reset_at);
    integer t,i,j,edges,limit;
    reg [31:0] sum;
    begin
      count=length;advance=1;start=1;pulse();start=0;
      sum=0;edges=0;limit=length==0?1:DEPTH+II*((length>9?10:length)-1);
      for(t=0;t<1200 && done===0 && rst==0;t=t+1) begin
        seed=seed*1664525+1013904223;advance=seed[31];
        rst=edges==reset_at;
        if(advance && !rst) begin
          edges=edges+1;
          if(edges>=DEPTH && (edges-DEPTH)%II==0) begin
            i=(edges-DEPTH)/II;
            if(i<9 && words[i]>i) begin
              sum=sum+words[i]*17;
              words[i]=sum+1;
            end
          end
        end
        pulse();
        for(j=0;j<9;j=j+1)
          if(dut.mem_data[j]!==words[j]) $fatal(1,"guarded store at %d word %d",edges,j);
        if(done!==(!rst && edges==limit)) $fatal(1,"retirement at %d",edges);
      end
      if(!rst && (done!==1 || fault!==(length>9) ||
        result!==(length>9?0:sum) || (length>9 && fault_il==0))) $fatal(1,"result");
      rst=0;
    end
  endtask
  integer k;
  initial begin
    words[0]=0;words[1]=7;words[2]=1;words[3]='1;words[4]=4;
    words[5]=9;words[6]=3;words[7]=32'h80000000;words[8]=1;
    rst=1;pulse();rst=0;
    for(k=0;k<DEPTH+15;k=k+1) run(9,k);
    run(0,-1);run(9,-1);run(14,-1);run(9,-1);
    $display("PASS guarded stores");$finish;
  end
endmodule
