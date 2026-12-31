using System;
using System.Linq;
using System.Collections.Generic;
using Seamless.Database;
namespace Enterprise.Tables{
    public partial struct Denormalized{
        [Key]public partial int 受注番号{get;}
        [Key]public partial int 行番号{get;}
        public partial int 商品番号{get;}
        public partial int 数量{get;}
        public partial decimal 売価{get;}
        public partial int 取引先番号{get;}
        public partial int 拠点番号{get;}
        public partial DateTime 受注日{get;}
    }
}
namespace Enterprise{
    public static class Comparison{
        public readonly record struct Result(int 受注番号,int 行番号,int 商品番号,int 数量,decimal 売価,int 取引先番号,int 拠点番号,DateTime 受注日);
        public static void Materialize(ApplicationDatabase db){
            var rows=db.Row.受注明細.Join(db.Row.受注,c=>c.受注番号,p=>p.受注番号,(c,p)=>new Result(c.受注番号,c.行番号,c.商品番号,c.数量,c.売価,p.取引先番号,p.拠点番号,p.受注日));
            db.Denormalized.InsertRange(rows.Select(r=>new Tables.Denormalized(new(r.受注番号,r.行番号),r.商品番号,r.数量,r.売価,r.取引先番号,r.拠点番号,r.受注日)).ToArray());
        }
        internal static Action[] Changes(ApplicationDatabase db)=>[
            ()=>db.Denormalized.UpdateRange(db.Denormalized.Select(static r=>r.Key).ToArray(),r=>new(new(r.受注番号,r.行番号),r.商品番号,r.数量+1,r.売価,r.取引先番号,r.拠点番号,r.受注日)),
            ()=>db.Row.受注明細.UpdateRange(db.Row.受注明細.Select(static r=>r.Key).ToArray(),r=>new(new(r.受注番号,r.行番号),r.商品番号,r.数量+1,r.売価)),
            ()=>db.Relational.受注明細=new(db.Relational.受注明細.Select(r=>new Relations.Relational.受注明細(new(r.受注番号,r.行番号),r.商品番号,r.数量+1,r.売価)))
        ];
        extension(ApplicationDatabase.IReader q){
            public IEnumerable<Result> FlatRows=>q.Denormalized.Select(r=>new Result(r.受注番号,r.行番号,r.商品番号,r.数量,r.売価,r.取引先番号,r.拠点番号,r.受注日));
            public IEnumerable<Result> JoinedRows=>q.Row.受注明細.Join(q.Row.受注,c=>c.受注番号,p=>p.受注番号,(c,p)=>new Result(c.受注番号,c.行番号,c.商品番号,c.数量,c.売価,p.取引先番号,p.拠点番号,p.受注日));
        }
    }
}
