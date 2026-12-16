namespace Seamless.Management.Server;

internal sealed class ManagerExportDownloads:IDisposable{
    internal const int RetentionMinutes=10;
    private sealed record Download(string Session,string Name,Stream Stream,DateTimeOffset Expires);
    private readonly object gate=new();
    private readonly Dictionary<Guid,Download> downloads=[];
    private readonly Timer timer;
    private bool disposed;

    public ManagerExportDownloads(){
        this.timer=new Timer(_=>this.RemoveExpired(),null,TimeSpan.FromMinutes(1),TimeSpan.FromMinutes(1));
    }

    public Guid Add(string session,string name,Stream stream,CancellationToken cancellationToken=default){
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            cancellationToken.ThrowIfCancellationRequested();
            // 同一セッションで保管するのは最後の1件だけ。
            foreach(var (previous,item) in this.downloads){
                if(item.Session!=session){continue;}
                this.Remove(previous);
                break;
            }
            var ticket=Guid.NewGuid();
            this.downloads.Add(ticket,new(session,name,stream,DateTimeOffset.UtcNow.AddMinutes(RetentionMinutes)));
            return ticket;
        }
    }

    public (string Name,Stream Stream)? Take(Guid ticket,string? session){
        lock(this.gate){
            if(!this.downloads.TryGetValue(ticket,out var item)||item.Session!=session){return null;}
            if(item.Expires<=DateTimeOffset.UtcNow){
                this.Remove(ticket);
                return null;
            }
            this.downloads.Remove(ticket);
            return (item.Name,item.Stream);
        }
    }

    private void RemoveExpired(){
        lock(this.gate){
            var now=DateTimeOffset.UtcNow;
            foreach(var (ticket,item) in this.downloads){
                if(item.Expires<=now){this.Remove(ticket);}
            }
        }
    }

    private void Remove(Guid ticket){
        if(this.downloads.Remove(ticket,out var item)){item.Stream.Dispose();}
    }

    public void Dispose(){
        this.timer.Dispose();
        lock(this.gate){
            this.disposed=true;
            foreach(var ticket in this.downloads.Keys){this.Remove(ticket);}
        }
    }
}

internal sealed class ManagerExportDownloadSession(ManagerExportDownloads downloads,IManagerBrowserSessions sessions,Func<Task<string?>> sessionId){
    public async Task<string> RegisterAsync(string name,Stream stream,CancellationToken cancellationToken){
        try{
            var id=await sessionId().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _=sessions.Authenticate(id);
            foreach(var character in Path.GetInvalidFileNameChars()){name=name.Replace(character,'_');}
            var pathBase=sessions.PathBase;
            var ticket=downloads.Add(id!,name+".sql",stream,cancellationToken);
            return pathBase+"exports/"+ticket.ToString("D");
        }catch{
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
