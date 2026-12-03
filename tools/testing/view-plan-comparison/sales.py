def validation(cs,replace):
    cs=replace(cs,'catalog=LineItemsCandidate.AddAlternate(catalog);','catalog=SalesPlan.Add(catalog);')
    cs=replace(cs,'generated=LineItemsCandidate.Apply(generated,directory,paired:true);','generated=SalesPlan.Apply(generated,directory);')
    cs=replace(cs,'v.SourceSchema=="dbo"&&v.SourceName=="vAssocSeqLineItems"','v.SourceSchema=="Sales"&&v.SourceName=="vSalesPerson"')
    start=cs.index('                var alternate=database.Queries.Single')
    end=cs.index('                long MeasureSql',start)
    cs=cs[:start]+'''                var existing=database.Queries.Single(q=>q.Name=="Sales."+SalesPlan.Existing);
                var indexed=database.Queries.Single(q=>q.Name=="Sales."+SalesPlan.Indexed);
                var manager=assembly.GetType("SalesPrefixExperiment.Indexes",true)!;
                var budget=((global::Seamless.Execution.ExecutionScope)typeof(DatabaseContainer)
                    .GetField("executionResources",InstanceHidden)!.GetValue(database)!).Budget;
                var begin=(Action<global::Seamless.Execution.ResourceBudget,bool>)manager.GetMethod("Begin")!.CreateDelegate(typeof(Action<global::Seamless.Execution.ResourceBudget,bool>));
                var finish=(Func<long[]>)manager.GetMethod("End")!.CreateDelegate(typeof(Func<long[]>));
                var close=(Action)manager.GetMethod("Close")!.CreateDelegate(typeof(Action));
                var viewName=workload;
                try{
                    await Block(new[]{"current","fixed"},"main");
                    await Block(new[]{"existing","build","reuse"},"prefix");
                }finally{close();}
                async Task Block(string[] arms,string label){
                    for(int index=0;index<=12;index++){
                        workload=viewName+"."+label;
                        if(index%2==0)lastSqlRows=MeasureSql(index);
                        for(int position=0;position<arms.Length;position++){
                            int b=Math.Max(index-1,0);
                            var arm=arms[(b/2+(b%2==0?position:arms.Length-1-position))%arms.Length];
                            workload=viewName+"."+arm;
                            query=arm=="current"?original:arm=="fixed"||arm=="existing"?existing:indexed;
                            bool withIndex=arm=="build"||arm=="reuse";
                            if(withIndex)begin(budget,arm=="reuse");
                            try{
                                if(await MeasureNative(index,null)!=lastSqlRows)rowCountsMatch=false;
                            }finally{
                                if(withIndex){
                                    var costs=finish();
                                    Record($"{workload} prefix iteration={index} builds={costs[0]} build-ms={Stopwatch.GetElapsedTime(0,costs[1]).TotalMilliseconds:F3} reserved-bytes={costs[2]}");
                                    if(costs[0]!=(arm=="build"||index==0?3:0))throw new InvalidOperationException("Unexpected index lifetime");
                                }
                            }
                        }
                        workload=viewName+"."+label;
                        if(index%2!=0)lastSqlRows=MeasureSql(index);
                    }
                }
                workload=viewName;query=original;
''' +cs[end:]
    start=cs.index('                query=alternate;')
    end=cs.index('                if(!verifyOnly&&phaseTargets',start)
    return cs[:start]+'''                try{
                    foreach(var arm in new[]{"fixed","build","reuse"}){
                        query=arm=="fixed"?existing:indexed;
                        if(query==indexed)begin(budget,arm=="reuse");
                        try{
                            var check=await new global::Database.Verification.RowBagVerifier().CompareAsync(
                                SqlValues().ToAsyncEnumerable(),NativeValues().ToAsyncEnumerable(),directory,cancellationToken:comparisonToken);
                            Record($"{viewName}.{arm} comparison equal={check.Equal} sql-rows={check.ExpectedRows} native-rows={check.ActualRows}");
                            Assert.True(check.Equal,check.Reason);
                        }finally{if(query==indexed)finish();}
                    }
                }finally{close();}
''' +cs[end:]
