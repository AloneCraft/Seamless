using System.Net;
using System.Security.Cryptography.X509Certificates;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>保存済みの利用者として TLS で接続する。OS 所有者のパイプとは別に、利用者ごとの権限を確かめる。</summary>
internal static class StoredUserConnection{
    internal static Task Use(Seamless.Management.Server.ManagementService service,string name,string password,Func<ManagementClient,Task> test)=>
        ManagementTransport.WithServerCertificate(async certificate=>{
            await using var server=new Seamless.Management.Server.ManagementServer(service,certificate,new(IPAddress.Loopback,0));server.Start();
            using var client=new ManagementClient("localhost",server.Port,certificate);await client.LoginAsync(name,password);
            await test(client);
        });
}
