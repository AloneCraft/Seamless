using System.Globalization;
using System.Text;
namespace PartitionedTable;

internal static partial class Program{
    private static async Task<int> Main(string[] args){
        if(args.Length>=2&&args[0]=="verify"){await Verify(args[1]);return 0;}
        if(args.Length==2&&args[0]=="compare"){await CompareWithProduct(args[1]);return 0;}
        if(args.Length==4&&args[0]=="crash"){return await Crash(args[1],int.Parse(args[2],CultureInfo.InvariantCulture),int.Parse(args[3],CultureInfo.InvariantCulture));}
        if(args.Length==4&&args[0]=="crash-child"){await CrashChild(args[1],args[2],int.Parse(args[3],CultureInfo.InvariantCulture));return 0;}
        if(args.Length==4&&args[0]=="bench"){await Bench(args[1],args[2],int.Parse(args[3],CultureInfo.InvariantCulture));return 0;}
        if(args.Length==3&&args[0]=="alternate"){await Alternate(args[1],int.Parse(args[2],CultureInfo.InvariantCulture));return 0;}
        Console.Error.WriteLine("verify <空のディレクトリ> | compare <空のディレクトリ> | crash <空のディレクトリ> <回数> <乱数の種> | bench <partitioned|optimistic|exclusive> <空のディレクトリ> <行数> | alternate <空のディレクトリ> <行数>");return 2;
    }
    private static string NewDirectory(string root,string name){
        var path=Path.Combine(Path.GetFullPath(root),name);if(Directory.Exists(path)&&Directory.EnumerateFileSystemEntries(path).Any()){throw new ArgumentException("Use an empty directory: "+path);}
        Directory.CreateDirectory(path);return path;
    }
    private static void Require(bool condition,string message){if(!condition){throw new InvalidOperationException("検証に失敗: "+message);}}
    private static Account NewAccount(long id,long balance,long worker=0,long sequence=0){
        var random=new Random(unchecked((int)(id*31+balance*7919)));var note=new StringBuilder();var length=random.Next(0,40);
        for(var index=0;index<length;index++){if(random.Next(8)==0){note.Append('漢');}else{note.Append((char)random.Next('a','z'+1));}}
        return new(id,balance,worker,sequence,balance/100m,new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc).AddSeconds(id),(int)(id%7),note.ToString());
    }
}
