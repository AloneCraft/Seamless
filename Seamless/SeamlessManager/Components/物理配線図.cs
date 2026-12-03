using System.Text;

namespace Seamless.Management.Components;

internal static class 物理配線図{
    internal readonly record struct 点(double X,double Y){
        public override string ToString()=>FormattableString.Invariant($"{this.X:0.###} {this.Y:0.###}");
    }

    internal sealed record 線(string 系統,点[] 経路,string? 接続先=null);
    internal sealed record 交差(int 線番号,string パス);
    internal sealed record 図(string[] パス,交差[] 交差一覧);
    private readonly record struct 区間(int 番号,点 始,点 終);

    internal static 図 経路を描く(IReadOnlyList<線> 線一覧){
        const int 半径=5;
        var 垂直線=new List<区間>();
        for(var 番号=0;番号<線一覧.Count;番号++){
            var 点列=線一覧[番号].経路;
            for(var i=1;i<点列.Length;i++){
                if(点列[i-1].X==点列[i].X&&点列[i-1].Y!=点列[i].Y){
                    垂直線.Add(new(番号,点列[i-1],点列[i]));
                }
            }
        }

        var パス=new string[線一覧.Count];
        var 交差一覧=new List<交差>();
        for(var 番号=0;番号<線一覧.Count;番号++){
            var 線=線一覧[番号];
            var 出力=new StringBuilder().Append("M ").Append(線.経路[0]);
            for(var i=1;i<線.経路.Length;i++){
                var 始=線.経路[i-1];
                var 終=線.経路[i];
                if(始.Y==終.Y&&始.X!=終.X){
                    var 左=Math.Min(始.X,終.X);
                    var 右=Math.Max(始.X,終.X);
                    var 方向=Math.Sign(終.X-始.X);
                    var 交差X=垂直線.Where(縦=>線一覧[縦.番号].系統!=線.系統&&
                        左<縦.始.X&&縦.始.X<右&&
                        Math.Min(縦.始.Y,縦.終.Y)<始.Y&&始.Y<Math.Max(縦.始.Y,縦.終.Y))
                        .Select(縦=>縦.始.X).Distinct().OrderBy(x=>方向*x).ToArray();
                    for(var 位置=0;位置<交差X.Length;位置++){
                        var 最初=交差X[位置];
                        var 最後=最初;
                        // 間隔の狭い別系統は一つの弧でまとめて越える。
                        while(位置+1<交差X.Length&&Math.Abs(交差X[位置+1]-最後)<=半径*2){
                            最後=交差X[++位置];
                        }
                        var 入口=new 点(最初-方向*Math.Min(半径,Math.Abs(最初-始.X)),始.Y);
                        var 頂点=new 点((最初+最後)/2,始.Y-半径*2);
                        var 出口=new 点(最後+方向*Math.Min(半径,Math.Abs(最後-終.X)),始.Y);
                        出力.Append(" L ").Append(入口).Append(" Q ").Append(頂点).Append(' ').Append(出口);
                        交差一覧.Add(new(番号,$"M {入口} Q {頂点} {出口}"));
                    }
                }
                出力.Append(" L ").Append(終);
            }
            パス[番号]=出力.ToString();
        }
        return new(パス,交差一覧.ToArray());
    }

    internal sealed record 外部節(string ID,string? 親,double X,double 上,double 下,int 段);
    internal sealed record 外部配線(線[] 線一覧,(string 系統,点 場所)[] 接続点);

    internal static 外部配線 外部をつなぐ(外部節[] 節一覧){
        var 節=節一覧.ToDictionary(item=>item.ID,StringComparer.Ordinal);
        var 親別=節一覧.Where(item=>item.親 is not null&&item.親!=item.ID&&節.ContainsKey(item.親))
            .GroupBy(item=>item.親!,StringComparer.Ordinal).ToDictionary(group=>group.Key,group=>group.ToArray(),StringComparer.Ordinal);
        var 線一覧=new List<線>();
        var 接続点=new List<(string,点)>();
        var 上端=節一覧.GroupBy(item=>item.段).ToDictionary(group=>group.Key,group=>group.Min(item=>item.上));
        var 下端=節一覧.GroupBy(item=>item.段).ToDictionary(group=>group.Key,group=>group.Max(item=>item.下));
        var 枝順=new Dictionary<int,int>();
        var 列順=new Dictionary<double,int>();
        foreach(var (親ID,子一覧) in 親別){
            var 親=節[親ID];
            var 子段別=子一覧.GroupBy(item=>item.段).OrderBy(group=>group.Key).ToArray();
            var 列位置=列順.GetValueOrDefault(親.X);
            列順[親.X]=列位置+1;
            var 通路X=親.X+130+32d*列位置/(列位置+5)-16;
            var 入口Y=下端[親.段]+9;
            var 通路=子段別.Select(group=>{
                var 順=枝順.GetValueOrDefault(group.Key);
                枝順[group.Key]=順+1;
                return (Y:上端[group.Key]-12-32d*順/(順+5),子:group.ToArray());
            }).ToArray();
            var 先頭Y=Math.Min(入口Y,通路.Min(item=>item.Y));
            var 末尾Y=Math.Max(入口Y,通路.Max(item=>item.Y));
            線一覧.Add(new(親ID,[new(親.X,親.下),new(親.X,入口Y),new(通路X,入口Y)]));
            線一覧.Add(new(親ID,[new(通路X,先頭Y),new(通路X,末尾Y)]));
            if(先頭Y<入口Y&&入口Y<末尾Y){接続点.Add((親ID,new(通路X,入口Y)));}
            for(var i=0;i<通路.Length;i++){
                var (y,children)=通路[i];
                var 左=Math.Min(通路X,children.Min(item=>item.X));
                var 右=Math.Max(通路X,children.Max(item=>item.X));
                if(左<右){線一覧.Add(new(親ID,[new(左,y),new(右,y)]));}
                if(先頭Y<y&&y<末尾Y||左<通路X&&通路X<右){接続点.Add((親ID,new(通路X,y)));}
                foreach(var 子 in children){
                    線一覧.Add(new(親ID,[new(子.X,y),new(子.X,子.上)],子.ID));
                    if(左<子.X&&子.X<右){接続点.Add((親ID,new(子.X,y)));}
                }
            }
        }
        return new(線一覧.ToArray(),接続点.Distinct().ToArray());
    }
}
