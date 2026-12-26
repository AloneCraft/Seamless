using Seamless.Database.Rdbms;

namespace Management.Tests;

public sealed partial class ExternalOracle{
    // ---- 見本 ----
    private static readonly string[] functionTables=[
        "CREATE TABLE calls(id NUMBER(9) PRIMARY KEY,m NUMBER(9,2),n NUMBER(9),k NUMBER(4),w NUMBER(18),s VARCHAR2(20 CHAR),b VARCHAR2(10),t NVARCHAR2(20),d DATE,f BOOLEAN)",
        "CREATE TABLE prices(code VARCHAR2(10) PRIMARY KEY,grp NUMBER(4) NOT NULL,price NUMBER(9,2),name VARCHAR2(20 CHAR),since DATE,CONSTRAINT prices_name UNIQUE(grp,name))",
        "CREATE TABLE loose(id NUMBER(9),v NUMBER(9))",
        "INSERT INTO calls VALUES(1,10.25,3,2,123456789012345678,'alice','a1',N'Ab',DATE'2024-01-31',TRUE)",
        "INSERT INTO calls VALUES(2,-3.5,0,-7,-5,' b ','b2',N'ab',DATE'2024-02-29'+0.75,FALSE)",
        "INSERT INTO calls VALUES(3,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL)",
        "INSERT INTO calls VALUES(4,0.01,-1,9999,999999999999999999,'日本語','zz',N'日本',DATE'1999-12-31',NULL)",
        "INSERT INTO calls VALUES(5,9999999.99,999999999,0,0,'x','none',N'x',DATE'2024-12-31'+86399/86400,TRUE)",
        "INSERT INTO calls VALUES(6,2.45,7,1,7,'5','a1',N'',DATE'2020-02-29',FALSE)",
        "INSERT INTO prices VALUES('a1',1,100.5,'apple',DATE'2020-01-01')",
        "INSERT INTO prices VALUES('b2',1,NULL,'pear',DATE'2021-01-01')",
        "INSERT INTO prices VALUES('zz',2,0.05,'日本語',NULL)",
        "INSERT INTO loose VALUES(1,1)",
        "INSERT INTO loose VALUES(1,2)",
    ];
    /// <summary>関数と、それを呼ぶ式。</summary>
    private static readonly (string Name,string Sql,string Call)[] functions=[
        // 1つの式
        ("tax","(p calls.m%TYPE) RETURN NUMBER IS BEGIN RETURN ROUND(p*1.1,2); END;","tax(m)"),
        ("full_name","(a VARCHAR2,b VARCHAR2) RETURN VARCHAR2 AS BEGIN RETURN a||' '||b; END full_name;","full_name(s,b)"),
        ("joined","(a VARCHAR2,b VARCHAR2) RETURN VARCHAR2 DETERMINISTIC IS BEGIN RETURN a||b; END;","joined(s,b)"),
        ("is_blank","(p VARCHAR2) RETURN NUMBER IS BEGIN RETURN CASE WHEN TRIM(p) IS NULL THEN 1 ELSE 0 END; END;","is_blank(s)"),
        ("is_empty","(p IN VARCHAR2) RETURN BOOLEAN IS BEGIN RETURN p IS NULL; END;","is_empty(s)"),
        ("year_start","(p DATE) RETURN DATE IS BEGIN RETURN TRUNC(p,'YYYY'); END;","year_start(d)"),
        ("date_number","(p DATE) RETURN NUMBER IS BEGIN RETURN EXTRACT(YEAR FROM p)*10000+EXTRACT(MONTH FROM p)*100+EXTRACT(DAY FROM p); END;","date_number(d)"),
        ("month_start","(p DATE) RETURN DATE IS BEGIN RETURN TRUNC(p,'MM'); END;","month_start(d)"),
        ("only_null","(p NUMBER) RETURN VARCHAR2 IS BEGIN RETURN CASE WHEN p>5 THEN 'big' END; END;","only_null(n)"),
        ("nothing","RETURN NUMBER IS BEGIN RETURN 42; END;","nothing"),
        ("nothing_called","RETURN VARCHAR2 IS BEGIN RETURN 'x'; END;","nothing_called()"),
        ("\"Mixed\"","(\"Low\" NUMBER) RETURN NUMBER IS BEGIN RETURN ABS(\"Low\"); END;","CAST(\"Mixed\"(m) AS NUMBER(20,2))"),
        ("is_big","(p NUMBER) RETURN BOOLEAN IS BEGIN RETURN p>1; END;","is_big(m)"),
        ("national_cut","(p NVARCHAR2) RETURN NVARCHAR2 IS BEGIN RETURN SUBSTR(p,1,1); END;","national_cut(t)"),
        // 桁を書かない数
        ("same_number","(p NUMBER) RETURN NUMBER IS BEGIN RETURN p; END;","CAST(same_number(m) AS NUMBER(20,2))"),
        ("bigger","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN IF a>b THEN RETURN a; ELSE RETURN b; END IF; END;","CAST(bigger(m,n) AS NUMBER(20,2))"),
        ("rounded_number","(p NUMBER) RETURN NUMBER IS BEGIN RETURN ROUND(p,1)*2; END;","rounded_number(m)"),
        ("cast_number","(p NUMBER) RETURN NUMBER IS v NUMBER(12,2):=p; BEGIN RETURN v/4; END;","cast_number(m)"),
        ("whole_number","(p INTEGER) RETURN INTEGER IS BEGIN RETURN NVL(p,-1); END;","CAST(whole_number(n) AS NUMBER(18))"),
        ("zero_if_null","(p NUMBER) RETURN NUMBER IS BEGIN RETURN NVL(p,0); END;","CAST(zero_if_null(m) AS NUMBER(20,2))"),
        ("sign_name","(p NUMBER) RETURN VARCHAR2 IS BEGIN RETURN CASE SIGN(p) WHEN 1 THEN 'plus' WHEN 0 THEN 'zero' ELSE 'other' END; END;","sign_name(m)"),
        // 桁を書かない数の計算
        ("added","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN a+b-1.5; END;","CAST(added(m,n) AS NUMBER(24,8))"),
        ("added_wide","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN a-b; END;","CAST(added_wide(w,m) AS NUMBER(28,8))"),
        ("added_column","(a NUMBER,b calls.w%TYPE) RETURN NUMBER IS BEGIN RETURN b+a; END;","CAST(added_column(n,w) AS NUMBER(28,8))"),
        ("halved","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN (a+b)/2; END;","CAST(halved(m,n) AS NUMBER(24,8))"),
        ("shared","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN IF b=0 THEN RETURN NULL; END IF; RETURN ROUND(a/b,3); END;","CAST(shared(m,n) AS NUMBER(24,8))"),
        ("shared_cut","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN TRUNC(a/NULLIF(b,0)); END;","CAST(shared_cut(m,k) AS NUMBER(24,8))"),
        ("percent_left","(p NUMBER) RETURN NUMBER IS BEGIN RETURN 100-p/100; END;","CAST(percent_left(m) AS NUMBER(24,8))"),
        ("left_over","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN MOD(a,b); END;","CAST(left_over(m,k) AS NUMBER(24,8))"),
        ("cut_apart","(p NUMBER) RETURN NUMBER IS BEGIN RETURN p-TRUNC(p)+CEIL(p)-FLOOR(p-1); END;","CAST(cut_apart(m) AS NUMBER(24,8))"),
        ("rounded_far","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN ROUND(a+b,-2)+ROUND(a-b,12); END;","CAST(rounded_far(m,n) AS NUMBER(24,8))"),
        ("rounded_first","(a NUMBER,b calls.n%TYPE) RETURN NUMBER IS BEGIN RETURN ROUND(a,2)*b+a; END;","CAST(rounded_first(m,n) AS NUMBER(28,8))"),
        ("kept_steps","(a NUMBER,b NUMBER) RETURN NUMBER IS v NUMBER:=0; w NUMBER(12,1); BEGIN v:=v+a; v:=v-b; IF v>5 THEN v:=v/4; END IF; w:=v; RETURN v+w; END;","CAST(kept_steps(m,n) AS NUMBER(24,8))"),
        ("whole_steps","(a INTEGER,b INTEGER,c calls.m%TYPE) RETURN NUMBER IS v NUMBER; BEGIN v:=a*b+a; v:=v-c; RETURN v; END;","CAST(whole_steps(n,k,m) AS NUMBER(24,8))"),
        ("compared","(a NUMBER,b NUMBER) RETURN VARCHAR2 IS BEGIN RETURN CASE WHEN a-b>0 THEN 'more' WHEN a+0.5<b THEN 'less' ELSE 'near' END; END;","compared(m,n)"),
        ("product","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN a*b; END;","CAST(product(m,k) AS NUMBER(28,8))"),
        ("with_tax","(p NUMBER) RETURN NUMBER IS BEGIN RETURN p*1.08; END;","CAST(with_tax(m) AS NUMBER(24,8))"),
        ("line_total","(p_price NUMBER,p_count NUMBER,p_off NUMBER) RETURN NUMBER IS BEGIN RETURN ROUND(p_price*p_count*(1-p_off/100),2); END;","CAST(line_total(m,k,2.5) AS NUMBER(28,8))"),
        ("small_parts","(a NUMBER,b NUMBER) RETURN NUMBER IS v NUMBER; BEGIN v:=a*0.0001234; v:=v*b; RETURN v/0.5; END;","CAST(small_parts(m,m) AS NUMBER(28,12))"),
        ("scaled_share","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN ROUND(a*100/NULLIF(b,0),1); END;","CAST(scaled_share(m,k) AS NUMBER(24,8))"),
        ("chained","(a NUMBER,b NUMBER,c NUMBER) RETURN NUMBER IS BEGIN RETURN a*b*c; END;","CAST(chained(m,k,0.0333) AS NUMBER(28,12))"),
        ("product_added","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN a*b+b*0.125-a; END;","CAST(product_added(m,k) AS NUMBER(28,8))"),
        ("product_negated","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN -(a*b)*(-1.5); END;","CAST(product_negated(m,k) AS NUMBER(28,8))"),
        ("product_rounded","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN ROUND(a*b*0.000123,6)+TRUNC(a*b*0.000123,6)+ROUND(a*b,-1); END;","CAST(product_rounded(m,k) AS NUMBER(28,8))"),
        ("product_chosen","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN CASE WHEN a*b>20 THEN a*b WHEN a*b IS NULL THEN 0 ELSE a*0.5 END; END;","CAST(product_chosen(m,k) AS NUMBER(28,8))"),
        ("product_rest","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN MOD(a*b,7); END;","CAST(product_rest(m,k) AS NUMBER(28,8))"),
        ("product_mixed","(a NUMBER,p calls.w%TYPE) RETURN NUMBER IS BEGIN RETURN a*p*2; END;","CAST(product_mixed(k,n) AS NUMBER(28,8))"),
        ("product_fine","(a NUMBER) RETURN NUMBER IS BEGIN RETURN a*0.0000001234567; END;","CAST(product_fine(k) AS NUMBER(24,19))"),
        ("product_tiny","(a NUMBER) RETURN NUMBER IS BEGIN RETURN a*0.00000001234567*0.00000001234567+1; END;","CAST(product_tiny(k) AS NUMBER(28,26))"),
        ("product_held","(a NUMBER) RETURN NUMBER IS v NUMBER; w NUMBER; BEGIN v:=a*0.00000001234567; w:=v; v:=w*0.00000001234567; RETURN v+1; END;","CAST(product_held(k) AS NUMBER(28,26))"),
        ("product_early","(a NUMBER) RETURN NUMBER IS BEGIN IF a>1 THEN RETURN a*0.00000001234567*0.00000001234567+1; ELSIF a<0 THEN RETURN a; END IF; RETURN a*0.00000001234567; END;","CAST(product_early(k) AS NUMBER(28,26))"),
        ("product_shifted","(a NUMBER) RETURN NUMBER IS BEGIN RETURN a+1; END;","CAST(product_shifted(k) AS NUMBER(28,8))"),
        ("product_given","(a NUMBER) RETURN NUMBER IS BEGIN RETURN product_shifted(a*0.00000001234567*0.00000001234567); END;","CAST(product_given(k) AS NUMBER(28,26))"),
        ("product_selected","(a NUMBER) RETURN NUMBER IS v NUMBER; BEGIN SELECT SUM(price*a*0.00000001234567*0.00000001234567) INTO v FROM prices; RETURN v+1; END;","CAST(product_selected(k) AS NUMBER(28,26))"),
        ("in_views","(a NUMBER) RETURN NUMBER IS BEGIN RETURN a*2; END;","CAST(in_views(m)*k*0.0125+1 AS NUMBER(28,12))"),
        ("floored","(a NUMBER,b NUMBER) RETURN NUMBER IS BEGIN RETURN FLOOR(a/NULLIF(b,0)); END;","CAST(floored(m,k) AS NUMBER(24,8))"),
        // 変数
        ("with_local","(p calls.m%TYPE) RETURN NUMBER IS v NUMBER(12,3); r NUMBER; BEGIN v:=p*1.075; r:=v+1; RETURN r; END;","with_local(m)"),
        ("many_steps","(p calls.n%TYPE) RETURN NUMBER IS v NUMBER:=0; BEGIN v:=v+1; v:=v+p; v:=v*2; RETURN v; END;","many_steps(n)"),
        ("rounds_in","(p calls.m%TYPE) RETURN NUMBER IS v NUMBER(9); BEGIN v:=p; RETURN v; END;","rounds_in(m)"),
        ("rounds_out","(p calls.m%TYPE) RETURN calls.k%TYPE IS BEGIN IF p>9000 THEN RETURN 9999; END IF; RETURN p; END;","rounds_out(m)"),
        ("divides","(a calls.m%TYPE,b calls.k%TYPE) RETURN NUMBER IS v NUMBER(12,4); BEGIN IF b=0 THEN RETURN NULL; END IF; v:=a/b; RETURN v; END;","divides(m,k)"),
        ("binary_steps","(p calls.k%TYPE) RETURN PLS_INTEGER IS i PLS_INTEGER; j BINARY_INTEGER:=2; BEGIN i:=p; i:=i*j+1; RETURN i-j; END;","binary_steps(k)"),
        ("binary_rounds","(p calls.m%TYPE) RETURN NUMBER IS i PLS_INTEGER; BEGIN IF p<1000 THEN i:=p; END IF; RETURN i/4; END;","binary_rounds(m)"),
        ("constants_used","(p calls.m%TYPE) RETURN NUMBER IS c CONSTANT NUMBER(4,2):=1.08; limit_ CONSTANT PLS_INTEGER:=100; BEGIN RETURN ROUND(LEAST(p,limit_)*c,2); END;","constants_used(m)"),
        ("texts_built","(a VARCHAR2,b calls.b%TYPE) RETURN VARCHAR2 IS v VARCHAR2(100); w v%TYPE; BEGIN v:='['||b||']'; w:=v||'-'; RETURN w||a; END;","texts_built(s,b)"),
        ("flag_letter","(p NUMBER) RETURN VARCHAR2 IS c CHAR(1):='N'; BEGIN IF p>0 THEN c:='Y'; END IF; IF c='Y' THEN RETURN 'yes'; END IF; RETURN c; END;","flag_letter(m)"),
        ("dates_kept","(p DATE,q calls.k%TYPE) RETURN DATE IS v DATE:=TRUNC(p); w DATE; BEGIN w:=ADD_MONTHS(v,1); IF q>0 THEN w:=w+1; END IF; RETURN w; END;","dates_kept(d,k)"),
        ("not_set","(p NUMBER) RETURN VARCHAR2 IS v VARCHAR2(5); BEGIN IF p>0 THEN v:='set'; END IF; RETURN NVL(v,'none'); END;","not_set(m)"),
        ("boolean_kept","(p NUMBER) RETURN VARCHAR2 IS v BOOLEAN:=p>1; w BOOLEAN; BEGIN w:=NOT v; IF w THEN RETURN 'no'; ELSIF v THEN RETURN 'yes'; END IF; RETURN 'unknown'; END;","boolean_kept(m)"),
        ("shadowed","(p calls.n%TYPE) RETURN NUMBER IS v NUMBER(9):=1; BEGIN DECLARE v NUMBER(9,1):=2.5; BEGIN v:=v+1; shadowed.v:=v; END; DECLARE v VARCHAR2(3):='a'; BEGIN IF v='a' THEN NULL; END IF; END; RETURN v+p; END;","shadowed(n)"),
        ("labelled","(p calls.n%TYPE) RETURN NUMBER IS BEGIN <<outer_>> DECLARE v NUMBER(9):=5; BEGIN DECLARE v NUMBER(9):=6; BEGIN RETURN outer_.v*10+v+labelled.p; END; END; END;","labelled(n)"),
        // 分かれ道
        ("graded","(p calls.m%TYPE) RETURN VARCHAR2 IS BEGIN IF p IS NULL THEN RETURN 'none'; ELSIF p<0 THEN RETURN 'minus'; ELSIF p<10 THEN RETURN 'small'; END IF; RETURN 'large'; END;","graded(m)"),
        ("early_exit","(p calls.n%TYPE) RETURN NUMBER IS v NUMBER(12):=0; BEGIN IF p>100 THEN RETURN -1; END IF; IF p>5 THEN v:=10; END IF; IF p IS NULL THEN v:=v+1; RETURN v; END IF; v:=v+p; RETURN v; END;","early_exit(n)"),
        ("nested_ifs","(a calls.n%TYPE,b calls.m%TYPE) RETURN VARCHAR2 IS v VARCHAR2(10):='-'; BEGIN IF a>0 THEN IF b>0 THEN v:='++'; ELSE v:='+-'; END IF; ELSE IF b>0 THEN RETURN '-+'; END IF; END IF; RETURN v; END;","nested_ifs(n,m)"),
        ("case_steps","(p calls.k%TYPE) RETURN VARCHAR2 IS v VARCHAR2(10); BEGIN CASE p WHEN 1 THEN v:='one'; WHEN 2 THEN v:='two'; ELSE v:='other'; END CASE; CASE WHEN p>100 THEN RETURN 'huge'; WHEN p<0 THEN NULL; ELSE v:=v||'!'; END CASE; RETURN v; END;","case_steps(k)"),
        ("does_nothing","(p NUMBER) RETURN NUMBER IS BEGIN IF p>0 THEN NULL; ELSIF p<0 THEN RETURN -1; ELSE NULL; END IF; RETURN 1; END;","does_nothing(m)"),
        ("widens","(p calls.k%TYPE) RETURN NUMBER IS v NUMBER; BEGIN IF p>0 THEN v:=p; ELSE v:=p*0.125; END IF; v:=v-1; RETURN v; END;","widens(k)"),
        // 表を読む
        ("price_of","(p prices.code%TYPE) RETURN NUMBER IS v prices.price%TYPE; BEGIN SELECT price INTO v FROM prices WHERE code=p; RETURN v; EXCEPTION WHEN NO_DATA_FOUND THEN RETURN -1; END;","price_of(b)"),
        ("name_of","(p VARCHAR2) RETURN VARCHAR2 IS v VARCHAR2(20 CHAR):='?'; BEGIN BEGIN SELECT name INTO v FROM prices x WHERE x.code=p; EXCEPTION WHEN NO_DATA_FOUND THEN NULL; END; RETURN '<'||v||'>'; END;","name_of(b)"),
        ("two_columns","(p prices.code%TYPE) RETURN VARCHAR2 IS a prices.price%TYPE:=1; n prices.name%TYPE; BEGIN BEGIN SELECT price,name INTO a,n FROM prices WHERE code=p; a:=a*2; EXCEPTION WHEN NO_DATA_FOUND THEN n:='missing'; END; IF a>1 THEN RETURN n||'+'; END IF; RETURN n; END;","two_columns(b)"),
        ("after_found","(p prices.code%TYPE) RETURN VARCHAR2 IS n prices.name%TYPE; g prices.grp%TYPE; BEGIN SELECT grp INTO g FROM prices WHERE code=p; IF g=2 THEN RETURN 'second'; END IF; SELECT name INTO n FROM prices WHERE grp=g AND name='pear'; RETURN n; EXCEPTION WHEN NO_DATA_FOUND OR TOO_MANY_ROWS THEN RETURN 'no '||p; END;","after_found(b)"),
        ("counted","(p prices.grp%TYPE) RETURN NUMBER IS n NUMBER; BEGIN SELECT COUNT(*) INTO n FROM prices WHERE grp=p; RETURN n; END;","counted(k)"),
        ("summed","(p prices.grp%TYPE) RETURN NUMBER IS n NUMBER; t NUMBER; BEGIN SELECT COUNT(*),NVL(SUM(price),0) INTO n,t FROM prices WHERE grp<=p; IF n=0 THEN RETURN 0; END IF; RETURN ROUND(t/n,2); END;","summed(k)"),
        ("exists_in","(p prices.code%TYPE) RETURN VARCHAR2 IS n PLS_INTEGER; BEGIN SELECT COUNT(*) INTO n FROM prices WHERE code=p AND price IS NOT NULL; RETURN CASE WHEN n>0 THEN 'Y' ELSE 'N' END; END;","exists_in(b)"),
        ("from_dual","(p calls.d%TYPE) RETURN DATE IS v DATE; BEGIN SELECT LAST_DAY(p) INTO v FROM dual; SELECT v+1 INTO v FROM dual; RETURN v; END;","from_dual(d)"),
        ("reads_target","(p prices.grp%TYPE) RETURN NUMBER IS n NUMBER(12,2):=5; BEGIN SELECT NVL(SUM(price),0)+n INTO n FROM prices WHERE grp=p; RETURN n; END;","reads_target(k)"),
        ("column_first","(price calls.m%TYPE) RETURN NUMBER IS n NUMBER; BEGIN SELECT COUNT(*) INTO n FROM prices WHERE price=price; RETURN n; END;","column_first(m)"),
        ("query_in_condition","(p prices.code%TYPE) RETURN NUMBER IS n NUMBER; BEGIN SELECT MAX(price) INTO n FROM prices WHERE code IN(SELECT code FROM prices WHERE grp=1) AND code<>p; RETURN n; END;","query_in_condition(b)"),
        // 関数を呼ぶ関数
        ("calls_other","(p calls.m%TYPE) RETURN NUMBER IS BEGIN RETURN tax(p)+nothing; END;","calls_other(m)"),
        ("calls_reader","(p prices.code%TYPE) RETURN VARCHAR2 IS BEGIN IF price_of(p)>0 THEN RETURN name_of(p); END IF; RETURN NULL; END;","calls_reader(b)"),
    ];
    // 同じにならないので、理由を付けて断る関数。
    private static readonly (string Name,string Sql,string Reason)[] refusedFunctions=[
        ("bad_loop","(p NUMBER) RETURN NUMBER IS v NUMBER(9):=0; BEGIN FOR i IN 1..3 LOOP v:=v+i; END LOOP; RETURN v; END;","繰り返し"),
        ("bad_missing","(p NUMBER) RETURN NUMBER IS v NUMBER(9,2); BEGIN SELECT price INTO v FROM prices WHERE code='a'; RETURN v; END;","NO_DATA_FOUND"),
        ("bad_many","(p NUMBER) RETURN NUMBER IS w NUMBER(9); BEGIN SELECT v INTO w FROM loose WHERE id=p; RETURN w; EXCEPTION WHEN NO_DATA_FOUND THEN RETURN 0; END;","2つ以上"),
        ("bad_others","(p NUMBER) RETURN NUMBER IS BEGIN RETURN p; EXCEPTION WHEN OTHERS THEN RETURN 0; END;","WHEN OTHERS"),
        ("bad_out","(p NUMBER,q OUT NUMBER) RETURN NUMBER IS BEGIN q:=1; RETURN p; END;","OUT"),
        ("bad_end","(p NUMBER) RETURN NUMBER IS BEGIN IF p>0 THEN RETURN 1; END IF; END;","RETURN に届かない"),
        ("bad_length","(p VARCHAR2) RETURN VARCHAR2 IS v VARCHAR2(10); BEGIN v:=p; RETURN v; END;","長さを超え"),
        ("bad_bytes","(p calls.s%TYPE) RETURN VARCHAR2 IS v VARCHAR2(20); BEGIN v:=p; RETURN v; END;","長さを超え"),
        ("bad_char","(p NUMBER) RETURN VARCHAR2 IS v CHAR(5):='a'; BEGIN RETURN v; END;","空白の数"),
        ("bad_now","(p DATE) RETURN NUMBER IS BEGIN RETURN CASE WHEN SYSDATE>p THEN 1 ELSE 0 END; END;","SYSDATE"),
        ("bad_flag","(p NUMBER) RETURN NUMBER IS BEGIN IF flipped(p>1) THEN RETURN 1; END IF; RETURN 0; END;","BOOLEAN の引数"),
        ("bad_char_null","(p VARCHAR2) RETURN VARCHAR2 IS v CHAR(1); BEGIN v:=NVL(SUBSTR(p,1,1),''); RETURN v; END;","空白になります"),
        ("bad_char_empty","(p NUMBER) RETURN VARCHAR2 IS v CHAR(1):=''; BEGIN RETURN v; END;","空白になります"),
        ("bad_row","(p NUMBER) RETURN NUMBER IS v prices%ROWTYPE; BEGIN RETURN p; END;","ROWTYPE"),
        ("bad_cursor","(p NUMBER) RETURN NUMBER IS CURSOR c IS SELECT price FROM prices; v NUMBER; BEGIN OPEN c; FETCH c INTO v; CLOSE c; RETURN p; END;","カーソル"),
        ("bad_dynamic","(p NUMBER) RETURN NUMBER IS v NUMBER; BEGIN EXECUTE IMMEDIATE 'SELECT 1 FROM dual' INTO v; RETURN v; END;","EXECUTE IMMEDIATE"),
        ("bad_rights","(p NUMBER) RETURN NUMBER AUTHID CURRENT_USER IS BEGIN RETURN p; END;","CURRENT_USER"),
        ("bad_required","(p NUMBER) RETURN NUMBER IS v NUMBER NOT NULL:=1; BEGIN v:=p; RETURN v; END;","NOT NULL"),
        ("bad_float_type","(p NUMBER) RETURN BINARY_DOUBLE IS BEGIN RETURN p; END;","変換できません"),
        ("bad_quotient","(p calls.m%TYPE) RETURN NUMBER IS BEGIN RETURN p/3; END;","ROUND"),
        ("bad_case","(p calls.k%TYPE) RETURN NUMBER IS v NUMBER(1); BEGIN CASE p WHEN 1 THEN v:=1; END CASE; RETURN v; END;","ELSE の無い"),
        ("bad_self","(p calls.k%TYPE) RETURN NUMBER IS BEGIN IF p<=1 THEN RETURN 1; END IF; RETURN bad_self(p-1); END;","BAD_SELF"),
        ("bad_caller","(p NUMBER) RETURN NUMBER IS BEGIN RETURN bad_loop(1); END;","BAD_LOOP"),
        ("bad_writer","(p NUMBER) RETURN NUMBER IS PRAGMA AUTONOMOUS_TRANSACTION; BEGIN DELETE FROM loose; COMMIT; RETURN 1; END;","別の取引"),
        ("bad_literals","(p NUMBER) RETURN NUMBER IS BEGIN RETURN 2000000000*3; END;","2147483647"),
    ];
    // 取り込めるが、ビューや関数の中からは呼べない関数。
    private static readonly (string Name,string Sql) called=("flipped","(p BOOLEAN) RETURN BOOLEAN IS BEGIN RETURN NOT p; END;");
    // 取り込んだ C# から、関数の文を読み戻す共通の部品の、まだできない形。
    private static readonly string[] unread=["分岐にはローカル変数への代入が必要です。","ローカル変数の SQL 型を一意に特定できません。","のスカラー関数 dbo."];
    /// <summary>実物の関数と、取り込んで C# にした関数と、それをもう一度 Oracle へ書き出した関数が、同じ答えを返す。</summary>
    [ExternalOracleFact]public Task ImportedSimpleFunctionsGiveTheAnswersOfOracle()=>this.CompareFunctions(functions[..(functions.Length/2)],refusedFunctions[..(refusedFunctions.Length/2)]);
    [ExternalOracleFact]public Task ImportedBranchingFunctionsGiveTheAnswersOfOracle()=>this.CompareFunctions(functions[(functions.Length/2)..],refusedFunctions[(refusedFunctions.Length/2)..]);
    /// <summary>取り込んだ関数を、もう一度 Oracle へ書き出しても、同じ答えを返す。</summary>
    [ExternalOracleFact]public Task ImportedSimpleFunctionsGoOutAgain()=>this.GoOutAgain(functions[..(functions.Length/2)]);
    [ExternalOracleFact]public Task ImportedBranchingFunctionsGoOutAgain()=>this.GoOutAgain(functions[(functions.Length/2)..]);
    private async Task GoOutAgain((string Name,string Sql,string Call)[] chosen){
        var views=chosen.Select(static function=>"CALL_"+Named(function.Name).ToUpperInvariant()).ToArray();
        string[] refused;
        await using(var server=await Created(chosen,[])){
            using var imported=await Imported.CreateAsync(server);
            refused=(await imported.GoesOutAgain()).Problems;
            foreach(var line in refused){output.WriteLine("断る "+line[..Math.Min(260,line.Length)]);}
        }
        // 1つでも書けない物があると、書き出し全体が止まる。書ける関数だけで、もう一度確かめる。
        var unexpected=refused.Where(static problem=>!problem.StartsWith("書き出し dbo.",StringComparison.Ordinal)||!unread.Any(reason=>problem.Contains(reason,StringComparison.Ordinal))).ToArray();
        Assert.True(unexpected.Length==0,string.Join("\n",unexpected));
        var names=refused.Select(static problem=>problem["書き出し dbo.".Length..problem.IndexOf(':',StringComparison.Ordinal)]).ToHashSet(StringComparer.Ordinal);
        var written=chosen.Where((function,index)=>!names.Contains(Named(function.Name).ToUpperInvariant())&&!names.Contains(Named(function.Name))&&!names.Contains(views[index])).ToArray();
        await using var second=await Created(written,[]);
        using var again=await Imported.CreateAsync(second);
        var (compared,problems)=await again.GoesOutAgain();
        output.WriteLine($"もう一度書き出して比べた関数 {compared}、共通の部品がまだ読み戻せない関数 {chosen.Length-written.Length}: {string.Join(",",chosen.Except(written).Select(static function=>function.Name))}");
        Assert.True(problems.Length==0,string.Join("\n",problems));
        Assert.Equal(written.Length,compared);
    }
    private static string Named(string name)=>name.StartsWith('"')?name.Trim('"'):name.ToUpperInvariant();
    // 見本の関数と、それを呼ぶビューを作る。
    private static async Task<Origin> Created((string Name,string Sql,string Call)[] chosen,(string Name,string Sql,string Reason)[] refused){
        // 関数が呼ぶ関数を、先に作る。
        var all=new List<(string Name,string Sql)>();
        foreach(var (name,sql,_) in chosen){Add(name,sql);}
        foreach(var (name,sql,_) in refused){Add(name,sql);}
        var server=await Origin.CreateAsync([..functionTables,..all.Select(static function=>$"CREATE FUNCTION {function.Name}{(function.Sql.StartsWith('(')?"":" ")}{function.Sql}"),
            ..chosen.Select(static function=>$"CREATE VIEW CALL_{Named(function.Name).ToUpperInvariant()} AS SELECT id,{function.Call} r FROM calls")]);
        // 見本の関数そのものの書き間違い。
        Assert.Equal("NAME,TEXT\n",await server.RunAsync("SELECT name,text FROM all_errors WHERE owner=SYS_CONTEXT('USERENV','CURRENT_SCHEMA')"));
        return server;

        void Add(string name,string sql){
            if(all.Any(function=>function.Name==name)){return;}
            foreach(var needed in functions.Select(static function=>(function.Name,function.Sql)).Concat(refusedFunctions.Select(static function=>(function.Name,function.Sql))).Append(called)){
                if(needed.Name!=name&&global::System.Text.RegularExpressions.Regex.IsMatch(sql,"\\b"+needed.Name.Trim('"')+"\\b(?!\\.)")){Add(needed.Name,needed.Sql);}
            }
            all.Add((name,sql));
        }
    }
    private async Task CompareFunctions((string Name,string Sql,string Call)[] chosen,(string Name,string Sql,string Reason)[] refused){
        await using var server=await Created(chosen,refused);
        using var imported=await Imported.CreateAsync(server);
        var problems=new List<string>();
        foreach(var name in chosen.Select(static function=>Named(function.Name))){
            var view="CALL_"+name.ToUpperInvariant();
            var issues=string.Concat(imported.Issues.Where(issue=>issue.Name.Equals(name,StringComparison.OrdinalIgnoreCase)||issue.Name==view).Select(static issue=>"  "+issue.Code+" "+issue.Difference+"\n"));
            var (expected,actual)=(await server.RunAsync("SELECT * FROM "+view),imported.Run("SELECT * FROM dbo."+view));
            if(expected!=actual){problems.Add($"{name}\n  Oracle {expected.Replace("\n"," / ",StringComparison.Ordinal)}\n  C#     {actual.Replace("\n"," / ",StringComparison.Ordinal)}\n{issues}");}
        }
        foreach(var (name,_,reason) in refused){
            var issue=imported.Issues.FirstOrDefault(issue=>issue.Name==Named(name).ToUpperInvariant()&&issue.Code=="ORACLE_ROUTINE");
            if(issue?.Difference.Contains(reason,StringComparison.Ordinal)!=true){problems.Add($"{name} を断る理由が違います: {issue?.Difference}");}
        }
        output.WriteLine($"比べた関数 {chosen.Length}、断る関数 {refused.Length}、違い {problems.Count}");
        Assert.True(problems.Count==0,string.Join("\n",problems));
    }
}
