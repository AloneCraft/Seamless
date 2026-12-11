namespace Seamless.Management.Server;

internal sealed class ManagerExportDownloads:IDisposable{
    private sealed record Download(string Session,string Name,Stream Stream,DateTimeOffset Expires);
    private readonly object gate=new();
    private readonly Dictionary<Guid,Download> downloads=[];
    private readonly Timer timer;
    private bool disposed;

    public ManagerExportDownloads(){
        this.timer=new Timer(_=>this.RemoveExpired(),null,TimeSpan.FromMinutes(1),TimeSpan.FromMinutes(1));
    }

    public Guid Add(string session,string name,Stream stream){
        lock(this.gate){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            foreach(var previous in this.downloads.Where(item=>item.Value.Session==session).Select(item=>item.Key).ToArray()){
                this.Remove(previous);
            }
            var ticket=Guid.NewGuid();
            this.downloads.Add(ticket,new(session,name,stream,DateTimeOffset.UtcNow.AddMinutes(10)));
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
            foreach(var ticket in this.downloads.Where(item=>item.Value.Expires<=now).Select(item=>item.Key).ToArray()){
                this.Remove(ticket);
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
            foreach(var ticket in this.downloads.Keys.ToArray()){this.Remove(ticket);}
        }
    }
}

internal sealed class ManagerExportDownloadSession(ManagerExportDownloads downloads,IManagerBrowserSessions sessions,Func<Task<string?>> sessionId){
    public async Task<string> RegisterAsync(string name,Stream stream){
        try{
            var id=await sessionId().ConfigureAwait(false);
            _=sessions.Authenticate(id);
            var safeName=string.Concat(name.Select(character=>Path.GetInvalidFileNameChars().Contains(character)?'_':character));
            var ticket=downloads.Add(id!,safeName+".sql",stream);
            return sessions.PathBase+"exports/"+ticket.ToString("D");
        }catch{
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
