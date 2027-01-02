// SQL Server の既定のスキーマ名 dbo を、そのまま型の名前に使う。
#pragma warning disable CS8981
using Seamless.Database;
using Seamless.Database.SqlServer.Types;
using MaxLength=System.ComponentModel.DataAnnotations.MaxLengthAttribute;
namespace SeamlessDbApp.Schema{
    internal static partial class DatabaseGenerator;
    public sealed partial class ApplicationDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Schemas.dbo dbo=>new(this);
    }
}
namespace SeamlessDbApp.Schema.Schemas{
    public sealed partial class dbo(DatabaseContainer database):DatabaseSchema(database);
}
// 全体の桁数と小数の桁数。P10S2 は decimal(10,2)。
namespace SeamlessDbApp.Schema.DecimalFormats{
    public readonly struct P1S0:IFixedDecimalFormat{
        public static byte Precision=>1;
        public static byte Scale=>0;
    }
    public readonly struct P4S0:IFixedDecimalFormat{
        public static byte Precision=>4;
        public static byte Scale=>0;
    }
    public readonly struct P5S2:IFixedDecimalFormat{
        public static byte Precision=>5;
        public static byte Scale=>2;
    }
    public readonly struct P6S0:IFixedDecimalFormat{
        public static byte Precision=>6;
        public static byte Scale=>0;
    }
    public readonly struct P6S5:IFixedDecimalFormat{
        public static byte Precision=>6;
        public static byte Scale=>5;
    }
    public readonly struct P8S2:IFixedDecimalFormat{
        public static byte Precision=>8;
        public static byte Scale=>2;
    }
    public readonly struct P9S0:IFixedDecimalFormat{
        public static byte Precision=>9;
        public static byte Scale=>0;
    }
    public readonly struct P10S2:IFixedDecimalFormat{
        public static byte Precision=>10;
        public static byte Scale=>2;
    }
    public readonly struct P12S2:IFixedDecimalFormat{
        public static byte Precision=>12;
        public static byte Scale=>2;
    }
    public readonly struct P15S2:IFixedDecimalFormat{
        public static byte Precision=>15;
        public static byte Scale=>2;
    }
}
// 証券会社の取引を模した TPC-E の33表。名前、型、外部キーは、SQL Server の TPC_E を取り込んだ結果と同じ。
namespace SeamlessDbApp.Schema.Tables.dbo{
    using DecimalFormats;
    /// <summary>口座で取引できる人と権限。</summary>
    public partial struct ACCOUNT_PERMISSION{
        [Key(0)]public partial long AP_CA_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string AP_ACL{get;}
        [Key(1)][Collation("Japanese_CI_AS")][MaxLength(20)]public partial string AP_TAX_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string AP_L_NAME{get;}
        [Collation("Japanese_CI_AS")]public partial string AP_F_NAME{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<CUSTOMER_ACCOUNT>{Name="FK__ACCOUNT_P__AP_CA__07C12930",Columns=[new(nameof(AP_CA_ID),nameof(CUSTOMER_ACCOUNT.CA_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>顧客、会社、取引所の住所。</summary>
    public partial struct ADDRESS{
        [Key]public partial long AD_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string? AD_LINE1{get;}
        [Collation("Japanese_CI_AS")]public partial string? AD_LINE2{get;}
        [Collation("Japanese_CI_AS")][MaxLength(12)]public partial string AD_ZC_CODE{get;}
        [Collation("Japanese_CI_AS")]public partial string? AD_CTRY{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<ZIP_CODE>{Name="FK__ADDRESS__AD_ZC_C__3493CFA7",Columns=[new(nameof(AD_ZC_CODE),nameof(ZIP_CODE.ZC_CODE))],IsSystemNamed=true}
        ];
    }
    /// <summary>仲介人。取引数と手数料の合計を持つ。</summary>
    public partial struct BROKER{
        [Key]public partial long B_ID{get;}
        [Collation("Japanese_CI_AS")][MaxLength(4)]public partial string B_ST_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string B_NAME{get;}
        public partial FixedDecimal<P9S0> B_NUM_TRADES{get;}
        public partial FixedDecimal<P12S2> B_COMM_TOTAL{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<STATUS_TYPE>{Name="FK__BROKER__B_ST_ID__17036CC0",Columns=[new(nameof(B_ST_ID),nameof(STATUS_TYPE.ST_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>現金の動き。</summary>
    public partial struct CASH_TRANSACTION{
        [Key]public partial long CT_T_ID{get;}
        public partial System.DateTime CT_DTS{get;}
        public partial FixedDecimal<P10S2> CT_AMT{get;}
        [Collation("Japanese_CI_AS")]public partial string? CT_NAME{get;}
        internal static readonly TableColumnRule[] ColumnRules=[new(nameof(CT_DTS)){Storage=SqlColumnStorage.DateTime2,Length=7,Scale=3}];
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<TRADE>{Name="FK__CASH_TRAN__CT_T___17F790F9",Columns=[new(nameof(CT_T_ID),nameof(TRADE.T_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>取引の種類と顧客の C_TIER ごとの料金。</summary>
    public partial struct CHARGE{
        [Key(0)][Collation("Japanese_CI_AS")][MaxLength(3)]public partial string CH_TT_ID{get;}
        [Key(1)]public partial FixedDecimal<P1S0> CH_C_TIER{get;}
        public partial FixedDecimal<P10S2> CH_CHRG{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<TRADE_TYPE>{Name="FK__CHARGE__CH_TT_ID__18EBB532",Columns=[new(nameof(CH_TT_ID),nameof(TRADE_TYPE.TT_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>手数料率。CR_RATE は百分率で、0.50 は 0.50%。</summary>
    public partial struct COMMISSION_RATE{
        [Key(0)]public partial FixedDecimal<P1S0> CR_C_TIER{get;}
        [Key(1)][Collation("Japanese_CI_AS")][MaxLength(3)]public partial string CR_TT_ID{get;}
        [Key(2)][Collation("Japanese_CI_AS")][MaxLength(6)]public partial string CR_EX_ID{get;}
        [Key(3)]public partial int CR_FROM_QTY{get;}
        public partial int CR_TO_QTY{get;}
        public partial FixedDecimal<P5S2> CR_RATE{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<EXCHANGE>{Name="FK__COMMISSIO__CR_EX__1AD3FDA4",Columns=[new(nameof(CR_EX_ID),nameof(EXCHANGE.EX_ID))],IsSystemNamed=true},
            new TableForeignKey<TRADE_TYPE>{Name="FK__COMMISSIO__CR_TT__19DFD96B",Columns=[new(nameof(CR_TT_ID),nameof(TRADE_TYPE.TT_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>会社。</summary>
    public partial struct COMPANY{
        [Key]public partial long CO_ID{get;}
        [Collation("Japanese_CI_AS")][MaxLength(4)]public partial string CO_ST_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string CO_NAME{get;}
        [Collation("Japanese_CI_AS")][MaxLength(2)]public partial string CO_IN_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string CO_SP_RATE{get;}
        [Collation("Japanese_CI_AS")]public partial string CO_CEO{get;}
        public partial long CO_AD_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string CO_DESC{get;}
        public partial System.DateOnly CO_OPEN_DATE{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<ADDRESS>{Name="FK__COMPANY__CO_AD_I__2739D489",Columns=[new(nameof(CO_AD_ID),nameof(ADDRESS.AD_ID))],IsSystemNamed=true},
            new TableForeignKey<INDUSTRY>{Name="FK__COMPANY__CO_IN_I__2645B050",Columns=[new(nameof(CO_IN_ID),nameof(INDUSTRY.IN_ID))],IsSystemNamed=true},
            new TableForeignKey<STATUS_TYPE>{Name="FK__COMPANY__CO_ST_I__25518C17",Columns=[new(nameof(CO_ST_ID),nameof(STATUS_TYPE.ST_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>競合する会社と、競合している業種。</summary>
    public partial struct COMPANY_COMPETITOR{
        [Key(0)]public partial long CP_CO_ID{get;}
        [Key(1)]public partial long CP_COMP_CO_ID{get;}
        [Key(2)][Collation("Japanese_CI_AS")][MaxLength(2)]public partial string CP_IN_ID{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<COMPANY>{Name="FK__COMPANY_C__CP_CO__282DF8C2",Columns=[new(nameof(CP_CO_ID),nameof(COMPANY.CO_ID))],IsSystemNamed=true},
            new TableForeignKey<COMPANY>{Name="FK__COMPANY_C__CP_CO__29221CFB",Columns=[new(nameof(CP_COMP_CO_ID),nameof(COMPANY.CO_ID))],IsSystemNamed=true},
            new TableForeignKey<INDUSTRY>{Name="FK__COMPANY_C__CP_IN__2A164134",Columns=[new(nameof(CP_IN_ID),nameof(INDUSTRY.IN_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>顧客。C_TIER は1から3で、大きいほど取引が多い。</summary>
    public partial struct CUSTOMER{
        [Key]public partial long C_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string C_TAX_ID{get;}
        [Collation("Japanese_CI_AS")][MaxLength(4)]public partial string C_ST_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string C_L_NAME{get;}
        [Collation("Japanese_CI_AS")]public partial string C_F_NAME{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_M_NAME{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_GNDR{get;}
        public partial FixedDecimal<P1S0> C_TIER{get;}
        public partial System.DateOnly C_DOB{get;}
        public partial long C_AD_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_CTRY_1{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_AREA_1{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_LOCAL_1{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_EXT_1{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_CTRY_2{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_AREA_2{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_LOCAL_2{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_EXT_2{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_CTRY_3{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_AREA_3{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_LOCAL_3{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_EXT_3{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_EMAIL_1{get;}
        [Collation("Japanese_CI_AS")]public partial string? C_EMAIL_2{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<ADDRESS>{Name="FK__CUSTOMER__C_AD_I__09A971A2",Columns=[new(nameof(C_AD_ID),nameof(ADDRESS.AD_ID))],IsSystemNamed=true},
            new TableForeignKey<STATUS_TYPE>{Name="FK__CUSTOMER__C_ST_I__08B54D69",Columns=[new(nameof(C_ST_ID),nameof(STATUS_TYPE.ST_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>顧客の口座。CA_TAX_ST は 0 が非課税、1 が課税で源泉徴収あり、2 が課税で源泉徴収なし。</summary>
    public partial struct CUSTOMER_ACCOUNT{
        [Key]public partial long CA_ID{get;}
        public partial long CA_B_ID{get;}
        public partial long CA_C_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string? CA_NAME{get;}
        public partial FixedDecimal<P1S0> CA_TAX_ST{get;}
        public partial FixedDecimal<P12S2> CA_BAL{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<BROKER>{Name="FK__CUSTOMER___CA_B___0A9D95DB",Columns=[new(nameof(CA_B_ID),nameof(BROKER.B_ID))],IsSystemNamed=true},
            new TableForeignKey<CUSTOMER>{Name="FK__CUSTOMER___CA_C___0B91BA14",Columns=[new(nameof(CA_C_ID),nameof(CUSTOMER.C_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>顧客にかかる税率。国と地域の2行。</summary>
    public partial struct CUSTOMER_TAXRATE{
        [Key(0)][Collation("Japanese_CI_AS")][MaxLength(4)]public partial string CX_TX_ID{get;}
        [Key(1)]public partial long CX_C_ID{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<CUSTOMER>{Name="FK__CUSTOMER___CX_C___0D7A0286",Columns=[new(nameof(CX_C_ID),nameof(CUSTOMER.C_ID))],IsSystemNamed=true},
            new TableForeignKey<TAXRATE>{Name="FK__CUSTOMER___CX_TX__0C85DE4D",Columns=[new(nameof(CX_TX_ID),nameof(TAXRATE.TX_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>銘柄の1日ごとの値段と出来高。</summary>
    public partial struct DAILY_MARKET{
        [Key(0)]public partial System.DateOnly DM_DATE{get;}
        [Key(1)][Collation("Japanese_CI_AS")][MaxLength(15)]public partial string DM_S_SYMB{get;}
        public partial FixedDecimal<P8S2> DM_CLOSE{get;}
        public partial FixedDecimal<P8S2> DM_HIGH{get;}
        public partial FixedDecimal<P8S2> DM_LOW{get;}
        public partial long DM_VOL{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<SECURITY>{Name="FK__DAILY_MAR__DM_S___2B0A656D",Columns=[new(nameof(DM_S_SYMB),nameof(SECURITY.S_SYMB))],IsSystemNamed=true}
        ];
    }
    /// <summary>取引所。EX_OPEN と EX_CLOSE は時刻を 930 や 1600 のように表す。</summary>
    public partial struct EXCHANGE{
        [Key][Collation("Japanese_CI_AS")][MaxLength(6)]public partial string EX_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string EX_NAME{get;}
        public partial FixedDecimal<P6S0> EX_NUM_SYMB{get;}
        public partial FixedDecimal<P4S0> EX_OPEN{get;}
        public partial FixedDecimal<P4S0> EX_CLOSE{get;}
        [Collation("Japanese_CI_AS")]public partial string? EX_DESC{get;}
        public partial long EX_AD_ID{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<ADDRESS>{Name="FK__EXCHANGE__EX_AD___2BFE89A6",Columns=[new(nameof(EX_AD_ID),nameof(ADDRESS.AD_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>会社の四半期ごとの決算。</summary>
    public partial struct FINANCIAL{
        [Key(0)]public partial long FI_CO_ID{get;}
        [Key(1)]public partial FixedDecimal<P4S0> FI_YEAR{get;}
        [Key(2)]public partial FixedDecimal<P1S0> FI_QTR{get;}
        public partial System.DateOnly FI_QTR_START_DATE{get;}
        public partial FixedDecimal<P15S2> FI_REVENUE{get;}
        public partial FixedDecimal<P15S2> FI_NET_EARN{get;}
        public partial FixedDecimal<P10S2> FI_BASIC_EPS{get;}
        public partial FixedDecimal<P10S2> FI_DILUT_EPS{get;}
        public partial FixedDecimal<P10S2> FI_MARGIN{get;}
        public partial FixedDecimal<P15S2> FI_INVENTORY{get;}
        public partial FixedDecimal<P15S2> FI_ASSETS{get;}
        public partial FixedDecimal<P15S2> FI_LIABILITY{get;}
        public partial long FI_OUT_BASIC{get;}
        public partial long FI_OUT_DILUT{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<COMPANY>{Name="FK__FINANCIAL__FI_CO__2CF2ADDF",Columns=[new(nameof(FI_CO_ID),nameof(COMPANY.CO_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>保有。買った取引ごとに1行。</summary>
    public partial struct HOLDING{
        [Key]public partial long H_T_ID{get;}
        public partial long H_CA_ID{get;}
        [Collation("Japanese_CI_AS")][MaxLength(15)]public partial string H_S_SYMB{get;}
        public partial System.DateTime H_DTS{get;}
        public partial FixedDecimal<P8S2> H_PRICE{get;}
        public partial int H_QTY{get;}
        internal static readonly TableColumnRule[] ColumnRules=[new(nameof(H_DTS)){Storage=SqlColumnStorage.DateTime2,Length=7,Scale=3}];
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<HOLDING_SUMMARY>{Name="FK__HOLDING__0F624AF8",Columns=[new(nameof(H_CA_ID),nameof(HOLDING_SUMMARY.HS_CA_ID)),new(nameof(H_S_SYMB),nameof(HOLDING_SUMMARY.HS_S_SYMB))],IsSystemNamed=true},
            new TableForeignKey<TRADE>{Name="FK__HOLDING__H_T_ID__0E6E26BF",Columns=[new(nameof(H_T_ID),nameof(TRADE.T_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>保有の数量を変えた取引の記録。</summary>
    public partial struct HOLDING_HISTORY{
        [Key(0)]public partial long HH_H_T_ID{get;}
        [Key(1)]public partial long HH_T_ID{get;}
        public partial int HH_BEFORE_QTY{get;}
        public partial int HH_AFTER_QTY{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<TRADE>{Name="FK__HOLDING_H__HH_H___10566F31",Columns=[new(nameof(HH_H_T_ID),nameof(TRADE.T_ID))],IsSystemNamed=true},
            new TableForeignKey<TRADE>{Name="FK__HOLDING_H__HH_T___114A936A",Columns=[new(nameof(HH_T_ID),nameof(TRADE.T_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>口座と銘柄ごとの保有数量の合計。</summary>
    public partial struct HOLDING_SUMMARY{
        [Key(0)]public partial long HS_CA_ID{get;}
        [Key(1)][Collation("Japanese_CI_AS")][MaxLength(15)]public partial string HS_S_SYMB{get;}
        public partial int HS_QTY{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<CUSTOMER_ACCOUNT>{Name="FK__HOLDING_S__HS_CA__123EB7A3",Columns=[new(nameof(HS_CA_ID),nameof(CUSTOMER_ACCOUNT.CA_ID))],IsSystemNamed=true},
            new TableForeignKey<SECURITY>{Name="FK__HOLDING_S__HS_S___1332DBDC",Columns=[new(nameof(HS_S_SYMB),nameof(SECURITY.S_SYMB))],IsSystemNamed=true}
        ];
    }
    /// <summary>業種。</summary>
    public partial struct INDUSTRY{
        [Key][Collation("Japanese_CI_AS")][MaxLength(2)]public partial string IN_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string IN_NAME{get;}
        [Collation("Japanese_CI_AS")][MaxLength(2)]public partial string IN_SC_ID{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<SECTOR>{Name="FK__INDUSTRY__IN_SC___2DE6D218",Columns=[new(nameof(IN_SC_ID),nameof(SECTOR.SC_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>銘柄ごとの最後の約定。</summary>
    public partial struct LAST_TRADE{
        [Key][Collation("Japanese_CI_AS")][MaxLength(15)]public partial string LT_S_SYMB{get;}
        public partial System.DateTime LT_DTS{get;}
        public partial FixedDecimal<P8S2> LT_PRICE{get;}
        public partial FixedDecimal<P8S2> LT_OPEN_PRICE{get;}
        public partial long LT_VOL{get;}
        internal static readonly TableColumnRule[] ColumnRules=[new(nameof(LT_DTS)){Storage=SqlColumnStorage.DateTime2,Length=7,Scale=3}];
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<SECURITY>{Name="FK__LAST_TRAD__LT_S___2EDAF651",Columns=[new(nameof(LT_S_SYMB),nameof(SECURITY.S_SYMB))],IsSystemNamed=true}
        ];
    }
    /// <summary>ニュース。NI_ITEM は本文。</summary>
    public partial struct NEWS_ITEM{
        [Key]public partial long NI_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string NI_HEADLINE{get;}
        [Collation("Japanese_CI_AS")]public partial string NI_SUMMARY{get;}
        public partial byte[] NI_ITEM{get;}
        public partial System.DateTime NI_DTS{get;}
        [Collation("Japanese_CI_AS")]public partial string NI_SOURCE{get;}
        [Collation("Japanese_CI_AS")]public partial string? NI_AUTHOR{get;}
        internal static readonly TableColumnRule[] ColumnRules=[new(nameof(NI_DTS)){Storage=SqlColumnStorage.DateTime2,Length=7,Scale=3}];
    }
    /// <summary>ニュースと会社の対応。</summary>
    public partial struct NEWS_XREF{
        [Key(0)]public partial long NX_NI_ID{get;}
        [Key(1)]public partial long NX_CO_ID{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<COMPANY>{Name="FK__NEWS_XREF__NX_CO__30C33EC3",Columns=[new(nameof(NX_CO_ID),nameof(COMPANY.CO_ID))],IsSystemNamed=true},
            new TableForeignKey<NEWS_ITEM>{Name="FK__NEWS_XREF__NX_NI__2FCF1A8A",Columns=[new(nameof(NX_NI_ID),nameof(NEWS_ITEM.NI_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>業種の大分類。</summary>
    public partial struct SECTOR{
        [Key][Collation("Japanese_CI_AS")][MaxLength(2)]public partial string SC_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string SC_NAME{get;}
    }
    /// <summary>銘柄。S_YIELD は百分率。</summary>
    public partial struct SECURITY{
        [Key][Collation("Japanese_CI_AS")][MaxLength(15)]public partial string S_SYMB{get;}
        [Collation("Japanese_CI_AS")]public partial string S_ISSUE{get;}
        [Collation("Japanese_CI_AS")][MaxLength(4)]public partial string S_ST_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string S_NAME{get;}
        [Collation("Japanese_CI_AS")][MaxLength(6)]public partial string S_EX_ID{get;}
        public partial long S_CO_ID{get;}
        public partial long S_NUM_OUT{get;}
        public partial System.DateOnly S_START_DATE{get;}
        public partial System.DateOnly S_EXCH_DATE{get;}
        public partial FixedDecimal<P10S2> S_PE{get;}
        public partial FixedDecimal<P8S2> S_52WK_HIGH{get;}
        public partial System.DateOnly S_52WK_HIGH_DATE{get;}
        public partial FixedDecimal<P8S2> S_52WK_LOW{get;}
        public partial System.DateOnly S_52WK_LOW_DATE{get;}
        public partial FixedDecimal<P10S2> S_DIVIDEND{get;}
        public partial FixedDecimal<P5S2> S_YIELD{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<COMPANY>{Name="FK__SECURITY__S_CO_I__339FAB6E",Columns=[new(nameof(S_CO_ID),nameof(COMPANY.CO_ID))],IsSystemNamed=true},
            new TableForeignKey<EXCHANGE>{Name="FK__SECURITY__S_EX_I__32AB8735",Columns=[new(nameof(S_EX_ID),nameof(EXCHANGE.EX_ID))],IsSystemNamed=true},
            new TableForeignKey<STATUS_TYPE>{Name="FK__SECURITY__S_ST_I__31B762FC",Columns=[new(nameof(S_ST_ID),nameof(STATUS_TYPE.ST_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>決済。</summary>
    public partial struct SETTLEMENT{
        [Key]public partial long SE_T_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string SE_CASH_TYPE{get;}
        public partial System.DateOnly SE_CASH_DUE_DATE{get;}
        public partial FixedDecimal<P10S2> SE_AMT{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<TRADE>{Name="FK__SETTLEMEN__SE_T___1BC821DD",Columns=[new(nameof(SE_T_ID),nameof(TRADE.T_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>顧客や取引などの状態。</summary>
    public partial struct STATUS_TYPE{
        [Key][Collation("Japanese_CI_AS")][MaxLength(4)]public partial string ST_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string ST_NAME{get;}
    }
    /// <summary>税率。TX_RATE は0から1。</summary>
    public partial struct TAXRATE{
        [Key][Collation("Japanese_CI_AS")][MaxLength(4)]public partial string TX_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string TX_NAME{get;}
        public partial FixedDecimal<P6S5> TX_RATE{get;}
    }
    /// <summary>取引。T_TRADE_PRICE は約定するまで NULL。</summary>
    public partial struct TRADE{
        [Key]public partial long T_ID{get;}
        public partial System.DateTime T_DTS{get;}
        [Collation("Japanese_CI_AS")][MaxLength(4)]public partial string T_ST_ID{get;}
        [Collation("Japanese_CI_AS")][MaxLength(3)]public partial string T_TT_ID{get;}
        public partial Bit T_IS_CASH{get;}
        [Collation("Japanese_CI_AS")][MaxLength(15)]public partial string T_S_SYMB{get;}
        public partial int T_QTY{get;}
        public partial FixedDecimal<P8S2> T_BID_PRICE{get;}
        public partial long T_CA_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string T_EXEC_NAME{get;}
        public partial FixedDecimal<P8S2>? T_TRADE_PRICE{get;}
        public partial FixedDecimal<P10S2> T_CHRG{get;}
        public partial FixedDecimal<P10S2> T_COMM{get;}
        public partial FixedDecimal<P10S2> T_TAX{get;}
        public partial Bit T_LIFO{get;}
        internal static readonly TableColumnRule[] ColumnRules=[new(nameof(T_DTS)){Storage=SqlColumnStorage.DateTime2,Length=7,Scale=3}];
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<CUSTOMER_ACCOUNT>{Name="FK__TRADE__T_CA_ID__1F98B2C1",Columns=[new(nameof(T_CA_ID),nameof(CUSTOMER_ACCOUNT.CA_ID))],IsSystemNamed=true},
            new TableForeignKey<STATUS_TYPE>{Name="FK__TRADE__T_ST_ID__1CBC4616",Columns=[new(nameof(T_ST_ID),nameof(STATUS_TYPE.ST_ID))],IsSystemNamed=true},
            new TableForeignKey<SECURITY>{Name="FK__TRADE__T_S_SYMB__1EA48E88",Columns=[new(nameof(T_S_SYMB),nameof(SECURITY.S_SYMB))],IsSystemNamed=true},
            new TableForeignKey<TRADE_TYPE>{Name="FK__TRADE__T_TT_ID__1DB06A4F",Columns=[new(nameof(T_TT_ID),nameof(TRADE_TYPE.TT_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>取引の状態が変わった記録。</summary>
    public partial struct TRADE_HISTORY{
        [Key(0)]public partial long TH_T_ID{get;}
        public partial System.DateTime TH_DTS{get;}
        [Key(1)][Collation("Japanese_CI_AS")][MaxLength(4)]public partial string TH_ST_ID{get;}
        internal static readonly TableColumnRule[] ColumnRules=[new(nameof(TH_DTS)){Storage=SqlColumnStorage.DateTime2,Length=7,Scale=3}];
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<TRADE>{Name="FK__TRADE_HIS__TH_T___208CD6FA",Columns=[new(nameof(TH_T_ID),nameof(TRADE.T_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>値段の条件がそろうのを待つ注文。</summary>
    public partial struct TRADE_REQUEST{
        [Key]public partial long TR_T_ID{get;}
        [Collation("Japanese_CI_AS")][MaxLength(3)]public partial string TR_TT_ID{get;}
        [Collation("Japanese_CI_AS")][MaxLength(15)]public partial string TR_S_SYMB{get;}
        public partial int TR_QTY{get;}
        public partial FixedDecimal<P8S2> TR_BID_PRICE{get;}
        public partial long TR_B_ID{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<BROKER>{Name="FK__TRADE_REQ__TR_B___245D67DE",Columns=[new(nameof(TR_B_ID),nameof(BROKER.B_ID))],IsSystemNamed=true},
            new TableForeignKey<SECURITY>{Name="FK__TRADE_REQ__TR_S___236943A5",Columns=[new(nameof(TR_S_SYMB),nameof(SECURITY.S_SYMB))],IsSystemNamed=true},
            new TableForeignKey<TRADE_TYPE>{Name="FK__TRADE_REQ__TR_TT__22751F6C",Columns=[new(nameof(TR_TT_ID),nameof(TRADE_TYPE.TT_ID))],IsSystemNamed=true},
            new TableForeignKey<TRADE>{Name="FK__TRADE_REQ__TR_T___2180FB33",Columns=[new(nameof(TR_T_ID),nameof(TRADE.T_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>取引の種類。</summary>
    public partial struct TRADE_TYPE{
        [Key][Collation("Japanese_CI_AS")][MaxLength(3)]public partial string TT_ID{get;}
        [Collation("Japanese_CI_AS")]public partial string TT_NAME{get;}
        public partial Bit TT_IS_SELL{get;}
        public partial Bit TT_IS_MRKT{get;}
    }
    /// <summary>値動きを見る銘柄の一覧の中身。</summary>
    public partial struct WATCH_ITEM{
        [Key(0)]public partial long WI_WL_ID{get;}
        [Key(1)][Collation("Japanese_CI_AS")][MaxLength(15)]public partial string WI_S_SYMB{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<SECURITY>{Name="FK__WATCH_ITE__WI_S___151B244E",Columns=[new(nameof(WI_S_SYMB),nameof(SECURITY.S_SYMB))],IsSystemNamed=true},
            new TableForeignKey<WATCH_LIST>{Name="FK__WATCH_ITE__WI_WL__14270015",Columns=[new(nameof(WI_WL_ID),nameof(WATCH_LIST.WL_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>値動きを見る銘柄の一覧。</summary>
    public partial struct WATCH_LIST{
        [Key]public partial long WL_ID{get;}
        public partial long WL_C_ID{get;}
        internal static readonly TableForeignKey[] ForeignKeyRules=[
            new TableForeignKey<CUSTOMER>{Name="FK__WATCH_LIS__WL_C___160F4887",Columns=[new(nameof(WL_C_ID),nameof(CUSTOMER.C_ID))],IsSystemNamed=true}
        ];
    }
    /// <summary>郵便番号と町。</summary>
    public partial struct ZIP_CODE{
        [Key][Collation("Japanese_CI_AS")][MaxLength(12)]public partial string ZC_CODE{get;}
        [Collation("Japanese_CI_AS")]public partial string ZC_TOWN{get;}
        [Collation("Japanese_CI_AS")]public partial string ZC_DIV{get;}
    }
}
