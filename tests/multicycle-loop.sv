// Independent word-level oracles for disjoint multiplier slices and recurrence.
module tb;
  reg clk=0,rst=0,start=0,advance=0;
  reg [31:0] count;
  wire pd,hd,pf,hf;
  wire [31:0] pr,hr;
  h_Polynomial p(clk,rst,start,advance,count,,pd,,pf,,,,,pr);
  h_Hash h(clk,rst,start,advance,count,,hd,,hf,,,,,hr);
  reg [31:0] a[0:4],b[0:4],seed=121416;
  task automatic pulse;
    begin #1;clk=1;#1;clk=0;end
  endtask
  task automatic run(input integer length,input integer reset_at);
    integer i,edges,t,issued;
    reg [31:0] poly,hash;
    begin
      rst=1;advance=0;pulse();rst=0;
      count=length;advance=1;start=1;pulse();start=0;
      poly=0;hash=0;edges=0;
      for(i=0;i<length && i<5;i=i+1) begin
        poly=poly+(((a[i]*17+i)^(b[i]+9))*31);
        hash=(hash^a[i])*16777619;
      end
      issued=length>5?6:length;
      for(t=0;t<256 && !(pd&&hd) && !rst;t=t+1) begin
        seed=seed*1664525+1013904223;advance=seed[30];
        rst=edges==reset_at;
        if(advance && !rst) edges=edges+1;
        pulse();
        if(rst) begin
          if({pd,hd}!==0)$fatal(1,"reset");
        end else begin
          if(pd!==(edges>=(length==0?1:issued+9)))$fatal(1,"polynomial issue");
          if(hd!==(edges>=(length==0?1:4*issued+1)))$fatal(1,"hash recurrence");
        end
      end
      if(!rst) begin
        if({pd,hd}!==2'b11)$fatal(1,"completion");
        if(length>5) begin
          if({pf,hf}!==2'b11 || pr!==0 || hr!==0)$fatal(1,"fault");
        end else if({pf,hf}!==0 || pr!==poly || hr!==hash)$fatal(1,"data");
      end
    end
  endtask
  integer k;
  initial begin
    a[0]=3;a[1]=5;a[2]=7;a[3]=11;a[4]=13;
    b[0]=17;b[1]=19;b[2]=23;b[3]=29;b[4]=31;
    for(k=0;k<21;k=k+1)run(5,k);
    for(k=0;k<=6;k=k+1)run(k,-1);
    $display("PASS multicycle 21 resets and seven lengths seed 121416");
    $finish;
  end
endmodule
