using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using System.Reflection;
using Seamless.Database.Query;

namespace Seamless.Database;

/// <summary>列に付けた [MaxLength(n)] を、行を書き込む前に確かめる。SQL からの書き込みと同じ番号のエラーにする。</summary>
internal static class TextLengthChecks{
    internal static class For<TRow>{
        private static readonly (string Name,int MaximumLength,Func<TRow,string?> Read)[] Columns=typeof(TRow)
            .GetProperties(BindingFlags.Public|BindingFlags.Instance)
            .Where(static property=>property.PropertyType==typeof(string)&&property.IsDefined(typeof(MaxLengthAttribute)))
            .Select(static property=>(DatabaseNames.Of(property),property.GetCustomAttribute<MaxLengthAttribute>()!.Length,Getter(property)))
            .ToArray();

        internal static Action<TRow>? Connect(string tableName,Action<TRow>? checks){
            if(Columns.Length==0){return checks;}
            return row=>{
                Check(tableName,row);
                checks?.Invoke(row);
            };
        }
        internal static void Check(string tableName,TRow row){
            foreach(var (name,maximumLength,read) in Columns){
                if(read(row) is{} text&&text.Length>maximumLength){
                    throw new SqlQueryException($"{tableName}.{name}: 文字列の長さ {text.Length} が、列の上限 {maximumLength} を超えています。",8152);
                }
            }
        }

        private static Func<TRow,string?> Getter(PropertyInfo property){
            var row=Expression.Parameter(typeof(TRow));
            return Expression.Lambda<Func<TRow,string?>>(Expression.Property(row,property),row).Compile();
        }
    }
}
