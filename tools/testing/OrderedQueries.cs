// REL サンプルのテスト用 Server/Database に追加する C# 公開関数。
// テーブルの列挙順には依存しない。複合主キーで行順を一意に決めてから同一商品を含む配列へ射影する。
using System.Linq;

namespace RELサンプル;

public static class 配列の順序検査{
    extension(Database.IReader q){
        public byte[] 商品番号の降順()=>q.商品.AsEnumerable().OrderByDescending(row=>row.商品ID)
            .Select(row=>checked((byte)row.商品ID)).ToArray();
        public byte[] 明細順の商品番号()=>q.注文明細.AsEnumerable().OrderByDescending(row=>row.注文ID).ThenByDescending(row=>row.行番号)
            .Select(row=>checked((byte)row.商品ID)).ToArray();
    }
}
