// All kernels use the same six words. Compare once after draining with stalls.
module tb;
  reg clk=0,rst=0,start=0,advance=1;
  reg [31:0] cols,rows,words[0:5],expected;
  wire done,fault;
  wire [31:0] result;
  bit bad;
  integer limit,ticks;
`ifdef MATRIX
  h_Matrix dut(clk,rst,start,advance,rows,cols,,done,,fault,,,,,result);
`elsif ODD
  h_OddRead dut(clk,rst,start,advance,cols,,done,,fault,,,,,result);
`else
  h_SharedMath dut(clk,rst,start,advance,cols,,done,,fault,,,,,result);
`endif
  task automatic tick;
    #1 clk=1; #1 clk=0;
  endtask
  initial begin
    words[0]=0; words[1]=1; words[2]=7; words[3]='1; words[4]=32'h80000000; words[5]=8;
    rst=1; tick(); rst=0;
    // Drive the ports explicitly. Verilator 5.020 dropped the zero assignment
    // when the column input was itself the inner loop counter.
    for(integer vector=0;vector<36;vector++) begin
      rows=vector/9;
      cols=vector%9;
      limit=cols;
`ifdef MATRIX
      limit=rows*cols;
`endif
      expected=0; bad=0;
      for(integer i=0;i<limit;i++) begin
`ifdef ODD
        if(i%2==1) begin
          if(i>=6) bad=1;
          else expected+=words[i];
        end
`elsif MATRIX
        if(i>=6) bad=1;
        else expected+=words[i]*17;
`else
        if(i>=6) bad=1;
        else expected+=((words[i]+3)*(i+5))^(words[i]*7);
`endif
      end
      advance=1; start=1; tick(); start=0;
      for(ticks=0;ticks<128 && !done;ticks++) begin
        advance=ticks%(3+rows)!=1;
        tick();
      end
      if(done!==1 || fault!==bad || result!==(bad?0:expected))
        $fatal(1,"rows %d cols %d done %b fault %b result %h expected %h bad %b",rows,cols,done,fault,result,expected,bad);
    end
    $display("PASS 36 cases");
    $finish;
  end
endmodule
