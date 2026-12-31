using System;
using System.Linq;
using System.Collections.Generic;
using Seamless.Database;
namespace EdgeCase.Tables{
    public partial struct Denormalized{
        [Key]public partial int Id0{get;}
        public partial int Id1{get;}
        public partial int Id2{get;}
        public partial int Value{get;}
    }
}
namespace EdgeCase{
    public static class Comparison{
        public readonly record struct Result(int Id0,int Id1,int Id2,int Value);
        public static void Materialize(ApplicationDatabase db){
            var rows=db.Row.Child0.Join(db.Row.Parent0,c=>new{c.Id0,c.Id1},p=>new{p.Id0,p.Id1},(c,p)=>new Result(c.Id0,c.Id1,c.Id2,p.Value));
            db.Denormalized.InsertRange(rows.Select(r=>new Tables.Denormalized(new(r.Id0),r.Id1,r.Id2,r.Value)).ToArray());
        }
        internal static Action[] Changes(ApplicationDatabase db)=>[
            ()=>db.Denormalized.UpdateRange(db.Denormalized.Select(static r=>r.Key).ToArray(),r=>new(new(r.Id0),r.Id1,r.Id2,r.Value+1)),
            ()=>db.Row.Parent0.UpdateRange(db.Row.Parent0.Select(static r=>r.Key).ToArray(),r=>new(new(r.Id0,r.Id1),r.Value+1)),
            ()=>db.Relational.Parent0=new(db.Relational.Parent0.Select(r=>new Relations.Relational.Parent0(new(r.Id0,r.Id1),r.Value+1)))
        ];
        extension(ApplicationDatabase.IReader q){
            public IEnumerable<Result> FlatRows=>q.Denormalized.Select(r=>new Result(r.Id0,r.Id1,r.Id2,r.Value));
            public IEnumerable<Result> JoinedRows=>q.Row.Child0.Join(q.Row.Parent0,c=>new{c.Id0,c.Id1},p=>new{p.Id0,p.Id1},(c,p)=>new Result(c.Id0,c.Id1,c.Id2,p.Value));
        }
    }
}
