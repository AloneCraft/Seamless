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
        var 段一覧=上端.Keys.Order().ToArray();
        var 段別番号=段一覧.Select((段,番号)=>(段,番号)).ToDictionary(item=>item.段,item=>item.番号);
        var 水平線=new List<(int 隙間,double 左,double 右)>();
        var 描画=new List<Action<double[]>>();
        int 通路を予約(int 隙間,double 左,double 右){
            水平線.Add((隙間,Math.Min(左,右),Math.Max(左,右)));
            return 水平線.Count-1;
        }
        var 列順=new Dictionary<double,int>();
        foreach(var (親ID,子一覧) in 親別){
            var 親=節[親ID];
            var 親段=段別番号[親.段];
            if(子一覧 is [var 単独]&&親.下<単独.上){
                var 子段=段別番号[単独.段];
                if(親.X==単独.X&&!節一覧.Any(他=>他.ID!=親ID&&他.ID!=単独.ID&&
                    他.上<単独.上&&親.下<他.下&&Math.Abs(他.X-親.X)<120)){
                    線一覧.Add(new(親ID,[new(親.X,親.下),new(単独.X,単独.上)],単独.ID));
                    continue;
                }
                if(子段==親段+1){
                    var 番号=通路を予約(子段,親.X,単独.X);
                    描画.Add(高さ=>{
                        var y=高さ[番号];
                        線一覧.Add(new(親ID,[new(親.X,親.下),new(親.X,y),new(単独.X,y),new(単独.X,単独.上)],単独.ID));
                    });
                    continue;
                }
            }
            var 子段別=子一覧.GroupBy(item=>item.段).OrderBy(group=>group.Key).ToArray();
            if(子段別.Length==1&&段別番号[子段別[0].Key]==親段+1){
                var 左=Math.Min(親.X,子一覧.Min(item=>item.X));
                var 右=Math.Max(親.X,子一覧.Max(item=>item.X));
                var 番号=通路を予約(親段+1,左,右);
                描画.Add(高さ=>{
                    var y=高さ[番号];
                    線一覧.Add(new(親ID,[new(親.X,親.下),new(親.X,y)]));
                    線一覧.Add(new(親ID,[new(左,y),new(右,y)]));
                    if(左<右&&(左<親.X&&親.X<右||子一覧.Any(子=>子.X==親.X))){接続点.Add((親ID,new(親.X,y)));}
                    foreach(var 子 in 子一覧){
                        線一覧.Add(new(親ID,[new(子.X,y),new(子.X,子.上)],子.ID));
                        if(左<子.X&&子.X<右){接続点.Add((親ID,new(子.X,y)));}
                    }
                });
                continue;
            }
            var 列位置=列順.GetValueOrDefault(親.X);
            列順[親.X]=列位置+1;
            var 通路X=親.X+130+Math.Clamp(列位置%2==0?-7d*列位置:7d*(列位置+1),-26,26);
            var 入口番号=通路を予約(親段+1,親.X,通路X);
            var 通路=子段別.Select(group=>{
                var children=group.ToArray();
                var 左=Math.Min(通路X,children.Min(item=>item.X));
                var 右=Math.Max(通路X,children.Max(item=>item.X));
                return (番号:通路を予約(段別番号[group.Key],左,右),左,右,子:children);
            }).ToArray();
            描画.Add(高さ=>{
                var 入口Y=高さ[入口番号];
                var 先頭Y=Math.Min(入口Y,通路.Min(item=>高さ[item.番号]));
                var 末尾Y=Math.Max(入口Y,通路.Max(item=>高さ[item.番号]));
                線一覧.Add(new(親ID,[new(親.X,親.下),new(親.X,入口Y),new(通路X,入口Y)]));
                if(先頭Y<末尾Y){線一覧.Add(new(親ID,[new(通路X,先頭Y),new(通路X,末尾Y)]));}
                if(先頭Y<入口Y&&入口Y<末尾Y){接続点.Add((親ID,new(通路X,入口Y)));}
                foreach(var (番号,左,右,children) in 通路){
                    var y=高さ[番号];
                    if(左<右){線一覧.Add(new(親ID,[new(左,y),new(右,y)]));}
                    if(先頭Y<y&&y<末尾Y||左<通路X&&通路X<右){接続点.Add((親ID,new(通路X,y)));}
                    foreach(var 子 in children){
                        線一覧.Add(new(親ID,[new(子.X,y),new(子.X,子.上)],子.ID));
                        if(左<子.X&&子.X<右){接続点.Add((親ID,new(子.X,y)));}
                    }
                }
            });
        }
        var 高さ=new double[水平線.Count];
        foreach(var 隙間 in 水平線.Select((線,番号)=>(線,番号)).GroupBy(item=>item.線.隙間)){
            var 段位置=隙間.Key;
            var 上=段位置==0?上端[段一覧[0]]-56:下端[段一覧[段位置-1]];
            var 下=段位置==段一覧.Length?上+56:上端[段一覧[段位置]];
            var 使用中=new List<double>();
            var 割当=new List<(int 番号,int 列)>();
            foreach(var (線,番号) in 隙間.OrderBy(item=>item.線.左)){
                var 列=使用中.FindIndex(右=>右+12<線.左);
                if(列<0){列=使用中.Count;使用中.Add(線.右);}
                else{使用中[列]=線.右;}
                割当.Add((番号,列));
            }
            var 間隔=Math.Clamp((下-上-28)/Math.Max(1,使用中.Count-1),0,18);
            var 先頭=(上+下-間隔*(使用中.Count-1))/2;
            foreach(var (番号,列) in 割当){高さ[番号]=先頭+間隔*列;}
        }
        foreach(var 経路 in 描画){経路(高さ);}
        return new(線一覧.ToArray(),接続点.Distinct().ToArray());
    }
}
