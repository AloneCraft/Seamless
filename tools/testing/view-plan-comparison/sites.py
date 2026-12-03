def instrument(cs,replace):
    anchor='var import=new ViewImportOptions'
    cs=replace(cs,anchor,'var sitePlans=new ViewSitePlans(name);\n        catalog=sitePlans.Add(catalog);\n        '+anchor)
    anchor="var assembly=CompileNative(context,generated);"
    cs=replace(cs,anchor,"generated=sitePlans.Apply(generated,directory);\n            "+anchor)
    cs=replace(cs,'foreach(var view in generated.Views){','foreach(var view in generated.Views.Where(v=>!v.SourceName.StartsWith("PlanCompare",StringComparison.Ordinal))){')
    cs=replace(cs,'using(var rows=new SqlServerImportSource','IReadOnlyDictionary<string,long> inputRows;\n            using(var rows=new SqlServerImportSource')
    cs=replace(cs,'var counts=GeneratedDatabaseLoader.Load(database,generated.Tables,rows);','var counts=GeneratedDatabaseLoader.Load(database,generated.Tables,rows);\n                inputRows=counts;')
    cs=replace(cs,'long lastSqlRows=0;','long lastSqlRows=0;\n                double siteElapsed=0;')
    cs=replace(cs,'var elapsed=Stopwatch.GetElapsedTime(start);\n                    process.Refresh();',
        'var elapsed=Stopwatch.GetElapsedTime(start);\n                    siteElapsed=elapsed.TotalMilliseconds;\n                    process.Refresh();')
    anchor='Assert.True(comparison.Equal,comparison.Reason);'
    return replace(cs,anchor,anchor+'''
                if(query!=null && sitePlans.Aliases.TryGetValue(query.Name,out var aliasName)){
                    await CompareSites(aliasName);
                }
                async Task CompareSites(string targetName){
                    string baseName=workload;
                    var original=query!;
                    var candidate=database.Queries.Single(q=>q.Name==targetName);
                    var select=assembly.GetType("ViewPointExperiment.PhysicalJoin",true)!;
                    var configure=select.GetMethod("Configure")!.CreateDelegate<Action<string,IReadOnlyDictionary<string,long>>>();
                    var evidence=select.GetMethod("Evidence")!.CreateDelegate<Func<string>>();
                    var evidencePath=Path.Combine(directory,targetName+".jsonl");
                    // All temp procedure changes are scoped to this connection. The hint is installed outside timing.
                    using(var sql=connection.CreateCommand()){
                        var path=Path.Combine(directory,schema+"."+table+".sqlplan");
                        var pin=global::System.Xml.Linq.XDocument.Load(path);
                        foreach(var node in pin.Descendants().Where(n=>n.Name.LocalName=="RunTimeInformation").ToArray())node.Remove();
                        var literal=pin.ToString(global::System.Xml.Linq.SaveOptions.DisableFormatting).Replace("'","''");
                        sql.CommandText="DROP PROCEDURE IF EXISTS #site_fixed";sql.ExecuteNonQuery();
                        sql.CommandText=$"CREATE PROCEDURE #site_fixed AS SELECT * FROM {QuoteSql(schema)}.{QuoteSql(table)} OPTION(MAXDOP 1,USE PLAN N'{literal}')";
                        sql.ExecuteNonQuery();
                    }
                    var naturalCommand=command.CommandText;
                    command.CommandText="EXEC #site_fixed";
                    try{
                        SaveSqlPlan();
                        File.Copy(Path.Combine(directory,schema+"."+table+".sqlplan"),Path.Combine(directory,targetName+".forced.sqlplan"),true);
                        var main=await CompareBlock("fixed",new[]{"current","hash","direct","manual"});
                        bool Wins(string arm){
                            return Enumerable.Range(0,2).All(parity=>{
                                var differences=Enumerable.Range(0,4).Select(i=>main[arm][1+parity+2*i]-main["current"][1+parity+2*i]).Order().ToArray();
                                return differences[1]+differences[2]<0;
                            });
                        }
                        var qualified=Wins("direct")||Wins("manual");
                        query=candidate;configure("train",inputRows);
                        workload=baseName+".training";
                        Assert.Equal(lastSqlRows,await MeasureNative(0,null));
                        File.WriteAllText(Path.Combine(directory,targetName+".training.json"),evidence());
                        await CompareBlock("validation",new[]{"current","direct","measured"});
                        var modesToVerify=new List<string>{"hash","direct","manual","measured"};
                        using var chosen=global::System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,targetName+".validation.measured.json")));
                        using var forced=global::System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,targetName+".validation.direct.json")));
                        var selections=chosen.RootElement.GetProperty("decisions");
                        var reference=forced.RootElement.GetProperty("decisions");
                        bool differs=selections.EnumerateObject().Any(p=>!reference.TryGetProperty(p.Name,out var target)||p.Value.GetProperty("Route").GetString()!=target.GetProperty("Route").GetString());
                        if(differs){
                            query=candidate;configure("observe",inputRows);workload=baseName+".probe-count";
                            Assert.Equal(lastSqlRows,await MeasureNative(0,null));
                            File.WriteAllText(Path.Combine(directory,targetName+".probe-count.json"),evidence());
                            await CompareBlock("cardinality",new[]{"current","direct","measured","observed"});
                            modesToVerify.Add("observed");
                        }
                        foreach(var mode in modesToVerify){
                            configure(mode,inputRows);query=candidate;
                            using var verificationDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(120));
                            comparisonToken=verificationDeadline.Token;
                            var check=await new global::Database.Verification.RowBagVerifier().CompareAsync(
                                SqlValues().ToAsyncEnumerable(),NativeValues().ToAsyncEnumerable(),directory,cancellationToken:comparisonToken);
                            File.AppendAllText(evidencePath,global::System.Text.Json.JsonSerializer.Serialize(new{
                                kind="verification",mode,qualified,check.Equal,check.ExpectedRows,check.ActualRows})+"\\n");
                            Assert.True(check.Equal,check.Reason);
                        }
                    }finally{command.CommandText=naturalCommand;query=original;workload=baseName;}
                    async Task<Dictionary<string,List<double>>> CompareBlock(string block,string[] modes){
                        var observations=modes.ToDictionary(v=>v,_=>new List<double>());
                        for(int i=0;i<=8;i++){
                            workload=baseName+".site-"+block;
                            if(i%2==0)lastSqlRows=MeasureSql(i);
                            for(int j=0;j<modes.Length;j++){
                                int b=Math.Max(0,i-1);var mode=modes[(b/2+(b%2==0?j:modes.Length-1-j))%modes.Length];
                                configure(mode,inputRows);query=mode=="current"?original:candidate;
                                workload=baseName+".site-"+block+"."+mode;
                                Assert.Equal(lastSqlRows,await MeasureNative(i,null));
                                observations[mode].Add(siteElapsed);
                                if(i==8)File.WriteAllText(Path.Combine(directory,targetName+"."+block+"."+mode+".json"),evidence());
                            }
                            workload=baseName+".site-"+block;
                            if(i%2!=0)lastSqlRows=MeasureSql(i);
                        }
                        return observations;
                    }
                }''')
