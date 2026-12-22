$ErrorActionPreference='Stop'
Add-Type -TypeDefinition ("using System; using System.Threading; using System.Collections.Generic;" + (Get-Content "$PSScriptRoot/../../UsbWriteGate.cs" -Raw) + @"
public static class GateTest {
 public static void Run(){
  var g=new UsbWriteGate();
  var order=new List<int>();
  var threads=new List<Thread>();
  g.Enter(0);
  for(int i=0;i<12;i++){
   int n=i;
   var t=new Thread(()=>{g.Enter(n<2?32768:64);order.Add(n);g.Exit();});
   t.IsBackground=true;
   threads.Add(t);t.Start();
   if(!SpinWait.SpinUntil(()=>t.ThreadState.HasFlag(ThreadState.WaitSleepJoin),2000))throw new Exception("enqueue");
  }
  g.Exit();
  foreach(var t in threads)if(!t.Join(3000))throw new Exception("stall");
  if(string.Join(",",order)!="2,3,4,5,0,6,7,8,9,1,10,11")throw new Exception("order");
  int active=0,total=0;
  System.Threading.Tasks.Parallel.For(0,50000,i=>{
   g.Enter(i%2==0?0:16384);
   if(Interlocked.Increment(ref active)!=1)throw new Exception("overlap");
   total++;
   Interlocked.Decrement(ref active);
   g.Exit();
  });
  if(total!=50000)throw new Exception("lost");
 }
}
"@)
[NexS.GateTest]::Run()
'FIFO, fairness and 50000 writes OK'
