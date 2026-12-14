// Independent integer reference with one expected write every two enabled
// edges after fill. Reset before an edge must suppress that edge's write.
module tb;
  reg clk=0,rst=0,start=0,advance=0;
  reg [31:0] base_addr,count;
  wire da,fa,dd,fd,df,ff;
  wire [31:0] dr,fr,di,fi;
  h_Dot d(clk,rst,start,advance,base_addr,count,da,dd,,df,,,,di,dr);
  h_Feedback f(clk,rst,start,advance,base_addr,count,fa,fd,,ff,,,,fi,fr);
  reg [31:0] a[0:4],original[0:4],coeff[0:4];
  reg [31:0] seed=121415;
  task automatic pulse;
    begin #1; clk=1; #1; clk=0; end
  endtask
  task automatic run(input integer first,input integer len,input integer cut);
    integer i,t,edges,good,issued;
    reg [31:0] dot,feedback;
    reg failed;
    begin
      rst=1; advance=0; pulse(); rst=0;
      base_addr=first;count=len;start=1;pulse();
      if({da,fa}!==0) $fatal(1,"accept under hold");
      advance=1; #1;
      if({da,fa}!==2'b11) $fatal(1,"accept missing");
      pulse(); start=0;edges=0;dot=0;feedback=0;
      good=0;
      for(i=0;i<len && first+i<5;i=i+1) begin
        dot=dot+original[first+i]*coeff[i];good=good+1;
      end
      failed=good<len;
      issued=failed?good+1:good;
      for(t=0;t<128 && !(dd && fd) && !rst;t=t+1) begin
        seed=seed*1664525+1013904223; advance=seed[30];
        rst=edges==cut;
        if(!rst && advance) begin
          edges=edges+1;
          if(edges>=4 && edges%2==0) begin
            i=(edges-4)/2;
            if(i<good) begin
              feedback=feedback+a[first+i]*coeff[i];
              a[first+i]=feedback;
            end
          end
        end
        pulse();
        for(i=0;i<5;i=i+1)
          if(f.mem_data[i]!==a[i]) $fatal(1,"write order at %d word %d",edges,i);
        if(rst) begin
          if({dd,fd}!==0) $fatal(1,"reset");
        end else begin
          if(dd!==(edges>=(len==0?1:issued+2))) $fatal(1,"dot II");
          if(fd!==(edges>=(len==0?1:issued*2+2))) $fatal(1,"store II");
        end
      end
      if(!rst) begin
        if({dd,fd}!==2'b11 || df!==failed || ff!==failed) $fatal(1,"completion");
        if(!failed && (dr!==dot || fr!==feedback)) $fatal(1,"arithmetic");
        if(failed && (di==0 || fi==0 || dr!==0 || fr!==0)) $fatal(1,"fault");
      end
    end
  endtask
  integer k;
  initial begin
    original[0]=3;original[1]=5;original[2]=7;original[3]=11;original[4]=13;
    coeff[0]=17;coeff[1]=19;coeff[2]=23;coeff[3]=29;coeff[4]=31;
    for(k=0;k<5;k=k+1)a[k]=original[k];
    for(k=0;k<12;k=k+1) run(0,5,k);
    run(0,0,-1);run(0,5,-1);run(3,4,-1);run(5,1,-1);run(1,3,-1);
    $display("PASS 12 phase resets, 5 transactions, seed 121415");
    $finish;
  end
endmodule
