"""Compile independent entries for fixed, manual and measured decisions using a frozen training profile."""
def validation(cs, replace):
    anchor = 'catalog=LineItemsCandidate.AddAlternate(catalog);'
    cs = replace(cs, anchor, anchor + '''
        catalog=LineItemsCandidate.AddAlternate(catalog,CostedLineItems.Manual);
        catalog=LineItemsCandidate.AddAlternate(catalog,CostedLineItems.Measured);''')
    anchor = 'generated=LineItemsCandidate.Apply(generated,directory,paired:true);'
    cs = replace(cs, anchor, anchor + '''
            generated=CostedLineItems.Select(generated,directory);''')
    start = cs.index('                var alternateCode=')
    end = cs.index('                long MeasureSql',start)
    cs = cs[:start] + '''                var arms = new[]{ ("current",original), ("fixed",alternate),
                    ("manual",database.Queries.Single(q=>q.Name=="dbo."+CostedLineItems.Manual)),
                    ("measured",database.Queries.Single(q=>q.Name=="dbo."+CostedLineItems.Measured)) };
                var scope=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"validation-scope.txt")).Trim();
                if(scope=="manual")arms=arms.Take(3).ToArray();
                else if(scope!="manual-and-measured")throw new InvalidDataException("Unknown validation scope");
                foreach(var (label,entry) in arms){
                    var code=(string?)sourceProperty.GetValue(entry);
                    if(string.IsNullOrWhiteSpace(code))throw new InvalidOperationException("Missing generated plan for "+label);
                    File.WriteAllText(Path.Combine(directory,label+".flinq.cs"),code);
                }
                var viewName=workload;
                for(int iteration=0;iteration<=2*arms.Length;iteration++){
                    workload=viewName;
                    if(iteration%2==0)lastSqlRows=MeasureSql(iteration);
                    for(int position=0;position<arms.Length;position++){
                        int block=Math.Max(0,iteration-1);
                        var arm=arms[(block/2+(block%2==0?position:arms.Length-1-position))%arms.Length];
                        workload=viewName+"."+arm.Item1;
                        query=arm.Item2;
                        if(await MeasureNative(iteration,null)!=lastSqlRows)rowCountsMatch=false;
                    }
                    workload=viewName;
                    if(iteration%2!=0)lastSqlRows=MeasureSql(iteration);
                }
                query=original;
''' + cs[end:]
    start=cs.index('                query=alternate;')
    end=cs.index('                if(!verifyOnly&&phaseTargets',start)
    return cs[:start] + '''                foreach(var arm in arms.Skip(1)){
                    query=arm.Item2;
                    var verified=await new global::Database.Verification.RowBagVerifier().CompareAsync(
                        SqlValues().ToAsyncEnumerable(),NativeValues().ToAsyncEnumerable(),directory,cancellationToken:comparisonToken);
                    Record($"{viewName}.{arm.Item1} comparison equal={verified.Equal} sql-rows={verified.ExpectedRows} native-rows={verified.ActualRows}");
                    Assert.True(verified.Equal,verified.Reason);
                }
                foreach(var arm in arms){
                    query=arm.Item2;
                    workload=viewName+".diagnostic."+arm.Item1;
                    await ProfileNative(lastSqlRows);
                }
                query=original;workload=viewName;
''' + cs[end:]
