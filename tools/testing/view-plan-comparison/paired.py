"""Instrument the existing frozen harness to alternate two normal DB entries on one loaded store."""
def prepare_pair(cs, replace):
    anchor='                long lastSqlRows=0;'
    cs=replace(cs, anchor,anchor+'''
                SaveSqlPlan();
                var naturalPath=Path.Combine(directory,schema+"."+table+".sqlplan");
                File.Copy(naturalPath,Path.Combine(directory,"natural.sqlplan"));
                var pin=global::System.Xml.Linq.XDocument.Load(naturalPath);
                foreach(var n in pin.Descendants().Where(n=>n.Name.LocalName=="RunTimeInformation").ToArray())n.Remove();
                var hint=pin.ToString(global::System.Xml.Linq.SaveOptions.DisableFormatting).Replace("'","''");
                using(var install=connection.CreateCommand()){
                    install.CommandTimeout=command.CommandTimeout;
                    install.CommandText=$"CREATE PROCEDURE #view_fixed AS SELECT {sqlColumns} FROM {QuoteSql(schema)}.{QuoteSql(table)} OPTION(MAXDOP 1, USE PLAN N'{hint}')";
                    install.ExecuteNonQuery();
                }
                command.CommandText="EXEC #view_fixed";
                SaveSqlPlan();''')
    cs = replace(cs,"var import=new ViewImportOptions", "catalog=LineItemsCandidate.AddAlternate(catalog);\n        var import=new ViewImportOptions")
    cs = replace(cs,"Apply(generated,directory)", "Apply(generated,directory,paired:true)")
    start = cs.index("                for(var iteration=0;!verifyOnly")
    end = cs.index("                long MeasureSql",start)
    cs = cs[:start] + '''                var original=query!;
                var alternate=database.Queries.Single(q=>q.Name=="dbo."+LineItemsCandidate.Alternate);
                var sourceProperty=typeof(DatabaseQuery).GetProperty("OptimizedCSharp",InstanceHidden)!;
                var alternateCode=(string?)sourceProperty.GetValue(alternate);
                File.WriteAllText(Path.Combine(directory,"fixed.flinq.cs"),alternateCode??"");
                if(string.IsNullOrWhiteSpace(alternateCode)||string.IsNullOrWhiteSpace((string?)sourceProperty.GetValue(original))){
                    throw new InvalidOperationException("Missing compiled query entry");
                }
                var viewName=workload;
                for(var iteration=0;iteration<=12;iteration++){
                    var sqlFirst=iteration%2==0;
                    workload=viewName;
                    if(sqlFirst)lastSqlRows=MeasureSql(iteration);
                    for(int arm=0;arm<2;arm++){
                        bool fixedPlan=(arm+iteration)%2!=0;
                        workload=viewName+(fixedPlan?".fixed":".current");
                        query=fixedPlan?alternate:original;
                        var n=await MeasureNative(iteration,null);
                        if(n!=lastSqlRows)rowCountsMatch=false;
                    }
                    workload=viewName;
                    if(!sqlFirst)lastSqlRows=MeasureSql(iteration);
                }
                query=original;

''' + cs[end:]
    key = 'Assert.True(comparison.Equal,comparison.Reason);'
    return replace(cs,key,key+'''
                query=alternate;
                var fixedComparison=await new global::Database.Verification.RowBagVerifier().CompareAsync(
                    SqlValues().ToAsyncEnumerable(),NativeValues().ToAsyncEnumerable(),directory,cancellationToken:comparisonToken);
                Record($"{viewName}.fixed comparison ms=0 equal={fixedComparison.Equal} sql-rows={fixedComparison.ExpectedRows} native-rows={fixedComparison.ActualRows}");
                Assert.True(fixedComparison.Equal,fixedComparison.Reason);
                using(var trainingRead=(IDisposable)beginRead.Invoke(database,[CancellationToken.None])!){
                    JoinCalibration.Train(path=>ReadNativeTable(trainingRead,path),directory);
                }''')
