# Visual Studio の非表示グリッドを実行し、管理ブリッジへ渡す行変更を検査する。
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
& "$repo/TestSeamless/Invoke-LocalProcess.ps1" -InitializeOnly -MaxLogicalProcessors 8|Out-Null
$ErrorActionPreference='Stop'
$v=& 'C:/Program Files (x86)/Microsoft Visual Studio/Installer/vswhere.exe' -latest -property installationPath
$dir=(New-Item -ItemType Directory -Path "$repo/bin/vs-grid-$([guid]::NewGuid().ToString('N'))").FullName

Copy-Item "$v/Common7/IDE/PrivateAssemblies/Newtonsoft.Json.dll" $dir -Force
@'
using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;
namespace Seamless.VisualStudio {
class SeamlessDbBridgeClient{
 public JObject sent;
 public JObject read;
 public Task<JObject> RequestAsync(string method,object args){
 if(method=="commitRows"){sent=JObject.FromObject(args);return Task.FromResult(new JObject());}
 read=JObject.FromObject(args);
 return Task.FromResult(JObject.Parse("{version:1,columns:[{name:'a',isNullable:false},{name:'b',isNullable:true}],rows:[{key:1,stamp:'abc',values:{a:2,b:3}}]}"));
 }
}
class Program{
[STAThread]static void Main(){try{Test();}catch(Exception ex){Console.WriteLine(ex.Message);Environment.ExitCode=1;}} static void Test(){
 var c=new SeamlessDbBridgeClient();
 using(var f=new SeamlessDbDataGridForm(c,"db","table")){
 var t=f.GetType(); var flags=BindingFlags.Instance|BindingFlags.NonPublic;
 object Call(string n,params object[] a)=>t.GetMethod(n,flags).Invoke(f,a);
 f.LoadAsync(null).Wait();
 if(c.read["expectedVersion"]!=null)throw new Exception("first page version");
 f.LoadAsync(JObject.Parse("{offset:100}")).Wait();
 if((long)c.read["expectedVersion"]!=1||(int)c.read["cursor"]["offset"]!=100)throw new Exception("next page version");
 var g=(DataGridView)t.GetField("grid",flags).GetValue(f);
 g.CurrentCell=g.Rows[0].Cells[0];
 if(t.GetMethod("PasteCells",flags)==null)throw new Exception("missing paste");
 Call("PasteCells","8\t9\t10");
 if(g[0,0].Value.ToString()!="2")throw new Exception("partial paste");
 Call("AddDraftRow");
 Call("PasteCells","null\t9");
 ((Task)Call("CommitAsync")).Wait();
 var error=((TextBox)t.GetField("errorBox",flags).GetValue(f)).Text;
 if(c.sent!=null||!error.Contains("a")||!error.Contains("NULL"))throw new Exception("required column");
 Call("PasteCells","8\tnull\r\n9\t10\r\n");
 ((Task)Call("CommitAsync")).Wait();
 var changes=(JArray)c.sent["changes"];
 if(changes.Count!=2||!changes.Any(x=>(int)x["kind"]==1&&(int)x["values"]["a"]==8&&x["values"]["b"].Type==JTokenType.Null)
    ||!changes.Any(x=>(int)x["kind"]==0&&(int)x["values"]["b"]==10))throw new Exception("paste");
 void Edit(int i,int j,string v){g.Rows[i].Cells[j].Value=v;Call("OnCellEdited",i,j);}
 Edit(0,0,"4");Edit(0,1,"5");
 ((Task)Call("CommitAsync")).Wait();
 Console.WriteLine(c.sent["changes"]);
 if(c.sent["changes"].Count()!=1||(int)c.sent["changes"][0]["values"]["a"]!=4||(int)c.sent["changes"][0]["values"]["b"]!=5)throw new Exception("expected one update with both edits");
 Call("AddDraftRow");Edit(1,0,"7");g.CurrentCell=g.Rows[1].Cells[0];Call("DeleteSelectedRow");
 if(g.Rows.Count!=1)throw new Exception("draft not removed");
 Edit(0,0,"9");g.CurrentCell=g.Rows[0].Cells[0];Call("DeleteSelectedRow");Call("DeleteSelectedRow");
 ((Task)Call("CommitAsync")).Wait();
 if(c.sent["changes"].Count()!=1||(int)c.sent["changes"][0]["kind"]!=2)throw new Exception("delete");
 Console.WriteLine("PASS");
 }
}
}}
'@ |Set-Content "$dir/check.cs" -Encoding utf8
& "$v/MSBuild/Current/Bin/Roslyn/csc.exe" /nologo "/out:$dir/check.exe" "/r:$dir/Newtonsoft.Json.dll" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Data.dll "$PSScriptRoot/VisualStudio/SeamlessDbDataGridForm.cs" "$dir/check.cs"
if($LASTEXITCODE){throw 'グリッド試験のコンパイル失敗'}
& "$dir/check.exe"
if($LASTEXITCODE){throw 'グリッド試験失敗'}
