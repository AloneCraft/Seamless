using Microsoft.SqlServer.TransactSql.ScriptDom;
namespace Seamless.Management.Components;
public partial class SQLクエリ{
    internal static 補完スコープ 補完用問い合わせ(TSqlParser 解析器,string 入力,int 開始,int 終了){
        const string 印="__SeamlessCompletion";
        foreach(var 挿入 in new[]{印,印+" = 1",印+")",印+") = 1",印+" ON 1 = 1"}){
            var 文=入力[..開始]+挿入+入力[終了..];
            var 訪問=new 補完用参照(開始);
            解析器.Parse(new StringReader(文),out _).Accept(訪問);
            if(訪問.問い合わせ.Count==0){continue;}
            var 定義=訪問.選択文?.WithCtesAndXmlNamespaces?.CommonTableExpressions;
            return new(開始,訪問.問い合わせ.OrderBy(式=>式.FragmentLength).ToArray(),
                定義?.Where(表=>表.StartOffset<=開始).ToArray()??[]);
        }
        return new(開始,[],[]);
    }
    private static bool 含む(TSqlFragment? 断片,int 位置)=>断片 is not null&&断片.StartOffset<=位置&&位置<断片.StartOffset+断片.FragmentLength;
    private sealed class 補完用参照(int 位置):TSqlFragmentVisitor{
        internal List<QuerySpecification> 問い合わせ{get;}=[];
        internal SelectStatement? 選択文{get;private set;}
        public override void ExplicitVisit(QuerySpecification node){
            if(!含む(node,位置)){return;}
            this.問い合わせ.Add(node);
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(SelectStatement node){
            if(!含む(node,位置)){return;}
            this.選択文=node;
            base.ExplicitVisit(node);
        }
    }
    internal sealed class 補完スコープ(int 位置,QuerySpecification[] 階層,CommonTableExpression[] 定義){
        internal QuerySpecification? 本体=>階層.FirstOrDefault();
        internal CommonTableExpression[] 共通表=>定義;
        internal async Task<(string Alias,string[] Columns)[]> 参照Async(string? 修飾,Func<string?,string,Task<string[]>> カタログ){
            var 結果=new List<(string Alias,string[] Columns)>();
            var 別名=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var 列名=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var 計算中=new HashSet<CommonTableExpression>();
            var 投影済み=new Dictionary<QueryExpression,string[]>();
            foreach(var 問合せ in 階層){
                if(問合せ.FromClause is not{} from){continue;}
                var 同階層=new List<(string Alias,string[] Columns)>();
                foreach(var 表 in from.TableReferences){
                    if(含む(from,位置)&&!含む(表,位置)){continue;}
                    foreach(var 参照 in テーブル(表,位置)){
                        var 名前=参照.Alias?.Value??(参照 as NamedTableReference)?.SchemaObject.BaseIdentifier?.Value;
                        if(名前 is null||!別名.Add(名前)||修飾 is not null&&!一致(名前,修飾)){continue;}
                        var 列=await 列一覧(参照);
                        同階層.Add((名前,修飾 is null?列.Where(項目=>!列名.Contains(項目)).ToArray():列));
                    }
                }
                結果.AddRange(同階層);
                列名.UnionWith(同階層.SelectMany(項目=>項目.Columns));
            }
            return 結果.ToArray();
            async Task<string[]> 列一覧(TableReferenceWithAlias 表){
                if(表 is QueryDerivedTable 派生){
                    return 派生.Columns.Count>0?派生.Columns.Select(列=>列.Value).ToArray():await 投影(派生.QueryExpression);
                }
                if(表 is not NamedTableReference 参照||参照.SchemaObject.BaseIdentifier is not{} 識別){return [];}
                var スキーマ=参照.SchemaObject.SchemaIdentifier?.Value;
                var 共通=スキーマ is null?定義.FirstOrDefault(項目=>項目.StartOffset<参照.StartOffset&&一致(項目.ExpressionName.Value,識別.Value)):null;
                if(共通 is null){return await カタログ(スキーマ,識別.Value);}
                if(共通.Columns.Count>0){return 共通.Columns.Select(列=>列.Value).ToArray();}
                if(!計算中.Add(共通)){return [];}
                var 結果列=await 投影(共通.QueryExpression);
                計算中.Remove(共通);
                return 結果列;
            }
            async Task<string[]> 投影(QueryExpression 式){
                if(投影済み.TryGetValue(式,out var 済)){return 済;}
                if(式 is BinaryQueryExpression 集合){return await 投影(集合.FirstQueryExpression);}
                if(式 is QueryParenthesisExpression 括弧){return await 投影(括弧.QueryExpression);}
                if(式 is not QuerySpecification 問合せ){return [];}
                var 列=new List<string>();
                foreach(var 要素 in 問合せ.SelectElements){
                    if(要素 is SelectScalarExpression 値){
                        var 名前=値.ColumnName?.Value??(値.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                        if(名前 is not null){列.Add(名前);}
                    }else if(要素 is SelectStarExpression 全列&&問合せ.FromClause is{} from){
                        var 対象=全列.Qualifier?.Identifiers.LastOrDefault()?.Value;
                        foreach(var 表 in from.TableReferences.SelectMany(表=>テーブル(表,-1))){
                            var 名前=表.Alias?.Value??(表 as NamedTableReference)?.SchemaObject.BaseIdentifier?.Value;
                            if(対象 is null||一致(対象,名前)){列.AddRange(await 列一覧(表));}
                        }
                    }
                }
                return 投影済み[式]=列.ToArray();
            }
        }
        private static bool 一致(string? 左,string? 右)=>string.Equals(左,右,StringComparison.OrdinalIgnoreCase);
        private static IEnumerable<TableReferenceWithAlias> テーブル(TableReference 表,int 位置){
            // ON からはその結合の両辺、APPLY の右辺からは左辺を参照できる。通常の派生表は兄弟を参照できない。
            switch(表){
                case JoinParenthesisTableReference 括弧:return テーブル(括弧.Join,位置);
                case JoinTableReference 結合:
                    if(含む(結合.FirstTableReference,位置)){return テーブル(結合.FirstTableReference,位置);}
                    if(含む(結合.SecondTableReference,位置)){
                        var 右=テーブル(結合.SecondTableReference,位置);
                        return 結合 is UnqualifiedJoin{UnqualifiedJoinType:UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply}?
                            テーブル(結合.FirstTableReference,-1).Concat(右):右;
                    }
                    return テーブル(結合.FirstTableReference,-1).Concat(テーブル(結合.SecondTableReference,-1));
                case TableReferenceWithAlias 項目 when !含む(項目,位置):return [項目];
                default:return [];
            }
        }
    }
}
