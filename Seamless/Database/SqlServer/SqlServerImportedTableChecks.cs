using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.SqlServer;

internal static class SqlServerImportedTableChecks{
    internal static bool CanApply(SqlServerConstraintExpression expression,IReadOnlyList<ColumnCatalog> columns)=>
        Supported(expression,name=>columns.FirstOrDefault(column=>column.Name==name)?.Type switch{
            null=>null,
            {RuntimeType:{} runtime} when runtime==typeof(Types.Money)||runtime==typeof(Types.SmallMoney)=>typeof(decimal),
            {RuntimeType:null,Kind:DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal}=>typeof(decimal),
            {RuntimeType:null,Kind:DatabaseTypeKind.Date}=>typeof(DateOnly),
            {RuntimeType:null,Kind:DatabaseTypeKind.DateTime}=>typeof(DateTime),
            _=>typeof(object)
        },name=>{
            var type=columns.FirstOrDefault(column=>column.Name==name)?.Type;
            if(type is{Kind:DatabaseTypeKind.String,RuntimeType:null}){return ReadTextCollation(type.SqlTypeName,type.Collation);}
            return null;
        });

    internal static class For<TRow>{
        private static readonly (string Name,bool IsNotTrusted,Func<TRow,bool?> Matches)[] Checks=Read();

        internal static Action<TRow>? Connect(string tableName,Action<TRow>? authored,bool deferUntrusted=false){
            if(Checks.Length==0){return authored;}
            return row=>{
                foreach(var check in Checks){
                    if(deferUntrusted&&check.IsNotTrusted){continue;}
                    bool? matches;
                    try{matches=check.Matches(row);}
                    catch(NotSupportedException error){
                        throw new NotSupportedException($"{tableName}.{check.Name}: {error.Message}",error);
                    }
                    if(matches==false){throw new TableCheckException(tableName,check.Name);}
                }
                authored?.Invoke(row);
            };
        }

        private static (string,bool,Func<TRow,bool?>)[] Read(){
            if(SqlTableDeclarations.Read(typeof(TRow)) is not{} features){return [];}
            using var document=JsonDocument.Parse(features);
            var properties=DatabaseDefinitionSchema.ReadRowColumns("","",typeof(TRow)).Select(item=>item.Member).OfType<PropertyInfo>()
                .ToDictionary(static property=>DatabaseNames.Of(property),StringComparer.Ordinal);
            var checks=new List<(string,bool,Func<TRow,bool?>)>();
            foreach(var feature in document.RootElement.EnumerateArray()){
                if(feature.GetProperty("Kind").GetString()!="CheckExpression"||feature.GetProperty("IsDisabled").GetBoolean()){continue;}
                if(feature.TryGetProperty("UsesPublishedCheckRule",out var editable)&&editable.GetBoolean()){continue;}
                var expression=feature.GetProperty("Expression").Deserialize<SqlServerConstraintExpression>();
                if(expression is null||!Supported(expression,name=>ColumnType(properties.GetValueOrDefault(name)),
                    name=>TextCollation(properties.GetValueOrDefault(name)))){continue;}
                checks.Add((feature.GetProperty("Name").GetString()!,
                    feature.TryGetProperty("IsNotTrusted",out var untrusted)&&untrusted.GetBoolean(),Bind(expression,properties)));
            }
            return checks.ToArray();
        }

        private static Type? ColumnType(PropertyInfo? property){
            if(property is null){return null;}
            var type=Nullable.GetUnderlyingType(property.PropertyType)??property.PropertyType;
            if(type==typeof(byte)||type==typeof(short)||type==typeof(int)||type==typeof(long)||type==typeof(Types.Money)
                ||type==typeof(Types.SmallMoney)||Types.FixedDecimal.IsType(type)){return typeof(decimal);}
            return type;
        }

        private static SqlCollation? TextCollation(PropertyInfo? property){
            if(property is null||property.PropertyType!=typeof(string)&&!IsFixedText(property.PropertyType)){return null;}
            var column=SqlColumnDeclarations.Read(property);
            var collation=property.GetCustomAttribute<CollationAttribute>()?.Name??column?.Collation;
            return ReadTextCollation(column?.SqlTypeName??"nvarchar",collation);
        }

        private static bool IsFixedText(Type type)=>typeof(Seamless.Collections.IFixedText).IsAssignableFrom(Nullable.GetUnderlyingType(type)??type);

        internal static Func<TRow,bool?> Bind(SqlServerConstraintExpression expression,IReadOnlyDictionary<string,PropertyInfo> properties){
            var row=Expression.Parameter(typeof(TRow));
            var clock=Expression.Variable(typeof(DateTime?),"clock");
            var usesClock=false;
            var result=Predicate(expression);
            if(usesClock){
                result=Expression.Block([clock],Expression.Assign(clock,Expression.Call(((Func<DateTime?>)ReadClock).Method)),result);
            }
            return Expression.Lambda<Func<TRow,bool?>>(result,row).Compile();

            Expression Column(SqlServerConstraintExpression value)=>Expression.Property(row,properties[value.Column!]);
            Expression Number(SqlServerConstraintExpression value){
                if(value.Operation==SqlConstraintOperation.Column){return Expression.Convert(Column(value),typeof(decimal?));}
                if(value.TryExactDecimal(out var number)){return Expression.Convert(Expression.Constant(number),typeof(decimal?));}
                if(value.Operation==SqlConstraintOperation.Null){return Expression.Constant(null,typeof(decimal?));}
                throw new InvalidOperationException();
            }
            Expression Date(SqlServerConstraintExpression value,bool convertToSqlDateTime){
                if(value.Operation==SqlConstraintOperation.Column){
                    var column=Column(value);
                    if(ColumnType(properties[value.Column!])==typeof(DateOnly)){
                        return Expression.Call(((Func<DateOnly?,bool,DateTime?>)AtMidnight).Method,
                            Expression.Convert(column,typeof(DateOnly?)),Expression.Constant(convertToSqlDateTime));
                    }
                    return Expression.Convert(column,typeof(DateTime?));
                }
                if(value.Operation==SqlConstraintOperation.Null){return Expression.Constant(null,typeof(DateTime?));}
                if(TryReadDate(value,out var date)){return Expression.Convert(Expression.Constant(date),typeof(DateTime?));}
                usesClock=true;
                if(value.Operation==SqlConstraintOperation.GetDate){return clock;}
                if(TryReadDateAdd(value,out var part,out var amount)){
                    return Expression.Call(((Func<SqlDatePart,int,DateTime?,DateTime?>)AddToSqlDateTime).Method,
                        Expression.Constant(part),Expression.Constant(amount),clock);
                }
                throw new InvalidOperationException();
            }
            static Expression TextColumn(Expression column){
                if(!IsFixedText(column.Type)){return column;}
                if(Nullable.GetUnderlyingType(column.Type) is null){return Expression.Call(column,nameof(ToString),Type.EmptyTypes);}
                return Expression.Condition(Expression.Property(column,"HasValue"),
                    Expression.Call(Expression.Property(column,"Value"),nameof(ToString),Type.EmptyTypes),Expression.Constant(null,typeof(string)));
            }
            Expression Text(SqlServerConstraintExpression value)=>value.Operation switch{
                SqlConstraintOperation.Column=>TextColumn(Column(value)),
                SqlConstraintOperation.String=>Expression.Constant(value.Literal,typeof(string)),
                SqlConstraintOperation.Null=>Expression.Constant(null,typeof(string)),
                SqlConstraintOperation.Upper=>Text(value.Left!),
                _=>throw new InvalidOperationException()
            };
            Expression Predicate(SqlServerConstraintExpression condition){
                var left=condition.Left!;
                var right=condition.Right!;
                if(condition.Operation==SqlConstraintOperation.And){return Expression.And(Predicate(left),Predicate(right));}
                if(condition.Operation==SqlConstraintOperation.Or){return Expression.Or(Predicate(left),Predicate(right));}
                if(condition.Operation is SqlConstraintOperation.IsNull or SqlConstraintOperation.IsNotNull){
                    var value=Column(left);
                    var isNull=Expression.Equal(Expression.Convert(value,typeof(object)),Expression.Constant(null));
                    return Expression.Convert(condition.Operation==SqlConstraintOperation.IsNull?isNull:Expression.Not(isNull),typeof(bool?));
                }
                if(ComparisonCollation(condition,name=>TextCollation(properties.GetValueOrDefault(name))) is{} collation){
                    var comparison=Expression.Call(((Func<string?,string?,SqlCollation,bool,bool,int?>)SqlCompare.CompareCheckText).Method,
                        Text(left),Text(right),Expression.Constant(collation),Expression.Constant(left.Operation==SqlConstraintOperation.Upper),
                        Expression.Constant(right.Operation==SqlConstraintOperation.Upper));
                    Func<int?,bool?> evaluate=condition.Operation==SqlConstraintOperation.Equal?SqlCompare.Equal:SqlCompare.NotEqual;
                    return Expression.Call(evaluate.Method,comparison);
                }
                var kind=condition.Operation switch{
                    SqlConstraintOperation.Equal=>ExpressionType.Equal,
                    SqlConstraintOperation.NotEqual=>ExpressionType.NotEqual,
                    SqlConstraintOperation.Less=>ExpressionType.LessThan,
                    SqlConstraintOperation.LessOrEqual=>ExpressionType.LessThanOrEqual,
                    SqlConstraintOperation.Greater=>ExpressionType.GreaterThan,
                    SqlConstraintOperation.GreaterOrEqual=>ExpressionType.GreaterThanOrEqual,
                    _=>throw new InvalidOperationException()
                };
                if(IsDateComparison(left,right,name=>ColumnType(properties.GetValueOrDefault(name)))){
                    var convertToSqlDateTime=UsesClock(left)||UsesClock(right);
                    return Expression.MakeBinary(kind,Date(left,convertToSqlDateTime),Date(right,convertToSqlDateTime),liftToNull:true,method:null);
                }
                return Expression.MakeBinary(kind,Number(left),Number(right),liftToNull:true,method:null);
            }
        }
    }

    private static bool Supported(SqlServerConstraintExpression expression,Func<string,Type?> columnType,
        Func<string,SqlCollation?> textCollation){
        return expression switch{
            {Operation:SqlConstraintOperation.And or SqlConstraintOperation.Or,Left:{} left,Right:{} right}
                =>Supported(left,columnType,textCollation)&&Supported(right,columnType,textCollation),
            {Operation:SqlConstraintOperation.IsNull or SqlConstraintOperation.IsNotNull,Left:{Operation:SqlConstraintOperation.Column,Column:{} column}}
                =>columnType(column) is not null,
            {Operation:SqlConstraintOperation.Equal or SqlConstraintOperation.NotEqual or SqlConstraintOperation.Less or
                SqlConstraintOperation.LessOrEqual or SqlConstraintOperation.Greater or SqlConstraintOperation.GreaterOrEqual,Left:{} left,Right:{} right}
                =>Number(left)&&Number(right)||IsDateComparison(left,right,columnType)||ComparisonCollation(expression,textCollation) is not null,
            _=>false
        };

        bool Number(SqlServerConstraintExpression value)=>value switch{
            {Operation:SqlConstraintOperation.Column,Column:{} name}=>columnType(name)==typeof(decimal),
            {Operation:SqlConstraintOperation.Null}=>true,
            _=>value.TryExactDecimal(out _)
        };
    }

    internal static SqlCollation? ReadTextCollation(string? type,string? collation){
        if(type is "nchar" or "nvarchar"&&collation is not null&&SqlValues.IsSupportedCollation(collation)){
            return SqlCollation.Get(collation);
        }
        return null;
    }

    internal static SqlCollation? UnicodeLikeCollation(SqlServerConstraintExpression expression,Func<string,SqlCollation?> columnCollation){
        if(expression is{Operation:SqlConstraintOperation.Like or SqlConstraintOperation.NotLike,
            Left:{Operation:SqlConstraintOperation.Column,Column:{} column},
            Right:{Operation:SqlConstraintOperation.String,Literal:{} pattern}}&&SqlCompare.IsPrintableAscii(pattern)){
            return columnCollation(column);
        }
        return null;
    }

    internal static SqlCollation? ComparisonCollation(SqlServerConstraintExpression expression,Func<string,SqlCollation?> columnCollation){
        if(expression is not{Operation:SqlConstraintOperation.Equal or SqlConstraintOperation.NotEqual,Left:{} left,Right:{} right}){
            return null;
        }
        var leftCollation=OperandCollation(left);
        var rightCollation=OperandCollation(right);
        if(leftCollation is not null&&(ReferenceEquals(leftCollation,rightCollation)||IsLiteral(right,leftCollation,left.Operation))){return leftCollation;}
        if(rightCollation is not null&&IsLiteral(left,rightCollation,right.Operation)){return rightCollation;}
        return null;

        SqlCollation? OperandCollation(SqlServerConstraintExpression value)=>value switch{
            {Operation:SqlConstraintOperation.Column,Column:{} name}=>columnCollation(name),
            {Operation:SqlConstraintOperation.Upper,Left:{} operand}=>OperandCollation(operand),
            _=>null
        };
        // Non-Unicode literals depend on the database code page outside ASCII.
        static bool IsLiteral(SqlServerConstraintExpression value,SqlCollation collation,SqlConstraintOperation other)=>value.Operation==SqlConstraintOperation.Null||
            value is{Operation:SqlConstraintOperation.String,Literal:{} literal}&&
            (SqlCompare.IsPrintableAscii(literal)||value.Unicode&&collation.IsBinary&&other!=SqlConstraintOperation.Upper);
    }

    internal static bool IsDateComparison(SqlServerConstraintExpression left,SqlServerConstraintExpression right,Func<string,Type?> columnType){
        var leftType=DateType(left);
        var rightType=DateType(right);
        return leftType is not null&&rightType==leftType||
            leftType is not null&&CompatibleWithDate(right,leftType)||
            rightType is not null&&CompatibleWithDate(left,rightType);

        Type? DateType(SqlServerConstraintExpression value){
            if(value is{Operation:SqlConstraintOperation.Column,Column:{} name}){
                var type=columnType(name);
                if(type==typeof(DateOnly)||type==typeof(DateTime)){return type;}
            }
            return null;
        }
        static bool CompatibleWithDate(SqlServerConstraintExpression value,Type type)=>
            value.Operation==SqlConstraintOperation.Null||value.Operation==SqlConstraintOperation.GetDate||
            TryReadDateAdd(value,out _,out _)||type==typeof(DateOnly)&&TryReadDate(value,out _);
    }

    internal static bool TryReadDate(SqlServerConstraintExpression value,out DateTime date)=>
        DateTime.TryParseExact(value.Operation==SqlConstraintOperation.String?value.Literal:null,"yyyy-MM-dd",
            CultureInfo.InvariantCulture,DateTimeStyles.None,out date);

    internal static bool TryReadDateAdd(SqlServerConstraintExpression value,out SqlDatePart part,out int amount){
        part=default;
        amount=default;
        if(value is not{Operation:SqlConstraintOperation.DateAddDay or SqlConstraintOperation.DateAddYear,Left:{} increment,
            Right:{Operation:SqlConstraintOperation.GetDate}}||
            !increment.TryExactDecimal(out var number)||number!=decimal.Truncate(number)||number<int.MinValue||number>int.MaxValue){return false;}
        part=value.Operation==SqlConstraintOperation.DateAddDay?SqlDatePart.Day:SqlDatePart.Year;
        amount=(int)number;
        return true;
    }

    internal static bool UsesClock(SqlServerConstraintExpression value)=>
        value.Operation is SqlConstraintOperation.GetDate or SqlConstraintOperation.DateAddDay or SqlConstraintOperation.DateAddYear;

    private static DateTime? ReadClock()=>DateAndTimeFunctions.GetDate(SqlSession.ForCurrentStatement());

    private static DateTime? AtMidnight(DateOnly? value,bool convertToSqlDateTime){
        var date=value?.ToDateTime(TimeOnly.MinValue);
        if(convertToSqlDateTime){return SqlTemporal.ToDateTime(date);}
        return date;
    }

    private static DateTime? AddToSqlDateTime(SqlDatePart part,int amount,DateTime? clock)=>
        SqlTemporal.ToDateTime(DateAndTimeFunctions.DateAdd(part,amount,clock));

}
