using System.Diagnostics; using System.Runtime.InteropServices; using System.Text; using System.Windows.Automation;
static class P {
 delegate bool EP(nint h, nint l);
 [DllImport("user32.dll")] static extern bool EnumWindows(EP p, nint l);
 [DllImport("user32.dll")] static extern bool IsWindowVisible(nint h);
 [DllImport("user32.dll")] static extern bool IsIconic(nint h);
 [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint h, out uint p);
 [DllImport("user32.dll")] static extern int GetWindowTextLength(nint h);
 [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint h,int a,out int v,int s);
 static CacheRequest Req(TreeScope s){ var r=new CacheRequest{AutomationElementMode=AutomationElementMode.Full,TreeScope=s,TreeFilter=Automation.ControlViewCondition};
  foreach(var p in new[]{AutomationElement.NameProperty,AutomationElement.AutomationIdProperty,AutomationElement.ControlTypeProperty,AutomationElement.BoundingRectangleProperty,AutomationElement.IsEnabledProperty,AutomationElement.IsOffscreenProperty,AutomationElement.IsKeyboardFocusableProperty,ValuePattern.ValueProperty}) r.Add(p); return r;}
 static int Walk(nint h,int max){ var r=Req(TreeScope.Element); var w=TreeWalker.ControlViewWalker; var st=new Stack<(AutomationElement,int)>(); st.Push((AutomationElement.FromHandle(h).GetUpdatedCache(r),0)); int n=0; var sw=Stopwatch.StartNew();
  while(st.Count>0&&n<max&&sw.ElapsedMilliseconds<10000){ var(e,d)=st.Pop(); n++; if(d>=22)continue; try{ var c=w.GetFirstChild(e,r); while(c!=null){st.Push((c,d+1)); c=w.GetNextSibling(c,r);} }catch{} } return n;}
 static int Count(AutomationElement e){int n=1; foreach(AutomationElement c in e.CachedChildren) n+=Count(c); return n;}
 static int Sub(nint h)=>Count(AutomationElement.FromHandle(h).GetUpdatedCache(Req(TreeScope.Element|TreeScope.Children|TreeScope.Descendants)));
 static string T(Func<int> f){ var ts=new List<double>(); int n=0; try{ f(); for(int i=0;i<7;i++){var s=Stopwatch.StartNew(); n=f(); ts.Add(s.Elapsed.TotalMilliseconds);} }catch(Exception e){return "ERR "+e.GetType().Name;} ts.Sort(); return $"n={n,5} med={ts[3],8:F1} max={ts[6],8:F1}";}
 [MTAThread] static void Main(){ EnumWindows((h,_)=>{ if(!IsWindowVisible(h)||IsIconic(h)||GetWindowTextLength(h)==0) return true; DwmGetWindowAttribute(h,14,out var ck,4); if(ck!=0) return true; GetWindowThreadProcessId(h,out var pid); string pn="?"; try{pn=Process.GetProcessById((int)pid).ProcessName;}catch{} 
   Console.WriteLine($"{pn,-22} walk {T(()=>Walk(h,100000))} | subtree {T(()=>Sub(h))}"); return true;},0); }
}
