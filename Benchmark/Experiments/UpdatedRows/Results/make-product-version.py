import re,sys,os,shutil
src,dst=sys.argv[1:]
D=dst+'/Benchmark/Experiments/UpdatedRows'; os.makedirs(D,exist_ok=True)
rd=lambda n:open(src+'/'+n,encoding='utf-8-sig').read()
def wr(n,s): open(D+'/'+n,'w').write(s)
wr('Rows.cs',rd('Rows.cs'))
c=rd('Correct.cs'); i=c.index('/// <summary>同じ操作をした普通の辞書'); j=c.index('/// <summary>確定した番号を1つずつ')
c=c[:i]+c[j:]
c=c.replace(',KeptOnUpdate kept)',')').replace('        HistoryStore.Saving=kept;HistoryStore.Verify=true;\n','')
c=re.sub(r'        var (columns|note|amount)=.*\n','',c).replace('_=>next.Value,kind==1?note:amount)','_=>next.Value)')
c='\n'.join(l for l in c.split('\n') if 'using KeptOnUpdate' not in l and 'using HistoryStore' not in l)
wr('Correct.cs',c)
d=rd('DatabaseMeasure.cs')
d='\n'.join(l for l in d.split('\n') if 'using KeptOnUpdate' not in l and 'using HistoryStore' not in l and 'HistoryStore.' not in l and 'RowColumns' not in l and 'new UpdatedColumns' not in l)
d=d.replace('foreach(var (name,kept,passes) in Modes.Database.OrderBy(_=>random.Next())){','{var name=Program.Label;').replace(',passes?columns[cell]:null','').replace(',UpdatedColumns? columns)',')').replace('columns is null?target.UpdateRange(ids,Next):target.UpdateRange(ids,Next,columns)','target.UpdateRange(ids,Next)').replace('new Random(23)','new Random(23+Program.Seed)').replace('if(round!=0){','if(round!=0){').replace(',round,result',',round=Program.Seed,result')
wr('DatabaseMeasure.cs',d)
s=rd('StoreMeasure.cs')
s='\n'.join(l for l in s.split('\n') if 'using KeptOnUpdate' not in l and 'HistoryStore.KeptBytes' not in l and 'HistoryStore.Saving' not in l and 'internal static readonly (string Name' not in l and '「A+列」' not in l and 'var row=RowColumns' not in l)
s=s.replace(',Columns:new UpdatedColumns(row,change.Columns)','').replace('foreach(var (name,kept) in Modes.Store.OrderBy(_=>random.Next())){','{var name=Program.Label;').replace('Trial(cell.Change,cell.Columns,cell.Repeat,make,kept)','Trial(cell.Change,cell.Repeat,make)').replace('least=HistoryStore.LeastSavedBytes,','').replace(',UpdatedColumns columns,',',').replace('Func<int,T> make,KeptOnUpdate kept)','Func<int,T> make)').replace('false,columns)','false)').replace('new Random(17)','new Random(17+Program.Seed)').replace(',round,result',',round=Program.Seed,result')
wr('StoreMeasure.cs',s)
wr('Program.cs','''using Seamless.Database;
using Seamless.FLinq;
using UpdatedRows;
[assembly:LinqIntercept(false)]
Program.Label=args[0];
Program.Seed=int.Parse(args[1]);
switch(args[2]){
    case "crash-write":await Crash.Write(args[3]);break;
    case "crash-read":await Crash.Read(args[3],int.Parse(args[4]));break;
    case "store":StoreMeasure.Run(args[3],1);break;
    default:await DatabaseMeasure.Run(args[3],args[4],Enum.Parse<DatabaseStorageMode>(args[5]),1);break;
}
internal partial class Program{internal static string Label="";internal static int Seed;}
''')
