using System.Reflection;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

[Collection(SourceBuildBudgetCollection.Name)]
public sealed partial class SourceProjectBuildInspection{
    [Theory][InlineData("8.0.0.0","10.0.0.0",true)][InlineData("10.0.0.0","10.0.0.0",true)][InlineData("11.0.0.0","10.0.0.0",false)]
    public void ReferenceBindingUsesRuntimeVersionRules(string requested,string loaded,bool expected){
        var reference=new AssemblyName("System.Runtime, Version="+requested+", Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");
        var runtime=new AssemblyName("System.Runtime, Version="+loaded+", Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");
        Assert.Equal(expected,SourceBuildArtifactInspector.CanBindReference(reference,runtime));
        runtime.SetPublicKeyToken(new byte[8]);
        Assert.False(SourceBuildArtifactInspector.CanBindReference(reference,runtime));
    }
    [Fact]
    public void CandidateCanBeCorrectedAfterAnUnsuccessfulValidation(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"candidate-"+Guid.NewGuid().ToString("N"));
        var database=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("candidate","Candidate");
        var definition=database with{Source=database.Source with{
            Defines=["DEBUG"],Files=[..database.Source.Files,new("Extra.cs","internal class Extra{")]
        }};
        using var store=ManagementStore.Initialize(root,"owner","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=service.AuthenticateLocal("owner");
        var first=service.SaveDraft(owner,new(definition,0,0){DatabaseChange=new(null)});
        Assert.False(service.Preview(owner,new(definition.Id,first.Revision)).CanApply);
        var fixedSource=definition.Source with{Files=[..database.Source.Files,new("Extra.cs","internal class Extra{}")]};
        var next=service.SaveDraft(owner,new(definition with{Source=fixedSource},first.Revision,0){DatabaseChange=new(null)});
        Assert.True(next.Revision>first.Revision);
        Assert.Equal(fixedSource.Files,service.FindDraft(owner,definition.Id)!.Definition.Source.Files);
    }
}
