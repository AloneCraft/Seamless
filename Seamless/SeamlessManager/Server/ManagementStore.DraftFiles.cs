using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management.Server;

public sealed partial class ManagementStore{
    private sealed record DraftFileRow(string DatabaseId,string Owner,long BaseVersion,long DraftRevision,string Change,DateTimeOffset SavedAt);
    private sealed record StoredDraft(DraftFileRow Row,string? SourceHash,DatabaseDraftChange? DatabaseChange,Draft? Draft,bool Editing=false,string? QueryDatabaseId=null){
        [System.Text.Json.Serialization.JsonIgnore] public bool Plain{get;init;}
        internal bool UnexpectedBody{get;init;}
    }
    private readonly Dictionary<string,StoredDraft> plainDrafts=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);

    private const string DraftHeader="// Seamless draft: ";
    private string DraftRoot=>Path.Combine(this.Root,"drafts");
    internal static string DraftHash(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static bool SameDraftPath(string first,string second)=>string.Equals(first,second,
        OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);

    private IEnumerable<(string Path,StoredDraft File)> DraftFiles(string root){
        ManagedFiles.CheckLinks(root);
        if(!Directory.Exists(root)){yield break;}
        foreach(var directory in Directory.EnumerateDirectories(root)){
            ManagedFiles.CheckLinks(directory);
            var name=Path.GetFileName(directory);
            var direct=Path.Combine(directory,name+".cs");
            if(ReadDraftFile(direct) is{Draft:not null} single){yield return(direct,single);}
            var users=Path.Combine(directory,"users");
            ManagedFiles.CheckLinks(users);
            if(!Directory.Exists(users)){continue;}
            foreach(var user in Directory.EnumerateDirectories(users)){
                ManagedFiles.CheckLinks(user);
                var path=Path.Combine(user,name==".queries"?"Draft.cs":name+".cs");
                if(ReadDraftFile(path) is{Draft:not null} file){yield return(path,file);}
            }
        }
    }

    private StoredDraft? ReadDraftFile(string path){
        ManagedFiles.CheckLinks(path);
        if(!File.Exists(path)){return null;}
        using var reader=OpenDraft(path);
        var line=reader.ReadLine();
        if(line?.StartsWith(DraftHeader,StringComparison.Ordinal)==true){return ParseDraftHeader(line,path,reader);}
        reader.DiscardBufferedData();reader.BaseStream.Position=0;
        return this.PlainDraft(path,reader.ReadToEnd());
    }

    private static StreamReader OpenDraft(string path){
        var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(stream.Length<=64L<<20){return new StreamReader(stream,new UTF8Encoding(false,true));}
        stream.Dispose();
        throw new ManagementException("Limit","下書きのファイルが大きすぎます。"+path);
    }

    private static StoredDraft ParseDraftHeader(string? line,string path,StreamReader reader){
        if(line?.StartsWith(DraftHeader,StringComparison.Ordinal)!=true){
            throw new InvalidDataException("下書きの先頭に管理コメントがありません。"+path);
        }
        var file=JsonSerializer.Deserialize<StoredDraft>(line.AsSpan(DraftHeader.Length),ManagementJson.Options)
            ??throw new InvalidDataException("下書きの管理コメントを読めません。"+path);
        return file.SourceHash is null&&reader.Peek()>=0?file with{UnexpectedBody=true}:file;
    }

    private static ManagementException DuplicateDraft(string first,string second)=>
        new("Conflict","同じDB ID・所有者の下書きが複数あります。"+first+" / "+second);

    private (string Path,StoredDraft File)? FindDraftFile(string owner,string id){
        var user=Normalize(owner);
        (string Path,StoredDraft File)? match=null;
        foreach(var entry in this.DraftFiles(this.DraftRoot)){
            if(entry.File.Row.DatabaseId!=id||Normalize(entry.File.Row.Owner)!=user){continue;}
            if(match is{} previous){throw DuplicateDraft(previous.Path,entry.Path);}
            match=entry;
        }
        return match;
    }

    /// <summary>所有者が保存し、まだ一度も公開していない DB の下書きの ID。</summary>
    internal string? FindUnpublishedDatabase(string owner,string database)=>
        this.DraftFiles(this.DraftRoot).Where(entry=>Normalize(entry.File.Row.Owner)==Normalize(owner)&&entry.File.Row.BaseVersion==0&&
            entry.File.Draft!.Definition is{Kind:DefinitionKind.Database} definition&&SameDraftPath(definition.Database,database)&&
            this.Read<DefinitionVersion>("active",definition.Id) is null).Select(entry=>entry.File.Row.DatabaseId).FirstOrDefault();

    // カタログ確定後、ファイルの差し替え前に停止しても、旧名を取得した別のDBには渡さない。
    private Draft? CurrentDraft(StoredDraft file,string? renamed=null,Dictionary<string,string?>? names=null){
        var draft=file.Draft!;
        if(file.QueryDatabaseId is{} id&&draft.Definition.Kind==DefinitionKind.Query){
            if(names is null||!names.TryGetValue(id,out renamed)){
                renamed=this.Read<DefinitionVersion>("active",id) is{Definition.Kind:DefinitionKind.Database} database?database.Database:null;
                if(names is not null){names.Add(id,renamed);}
            }
            if(renamed is null){return null;}
        }
        if(renamed is null||renamed==draft.Definition.Database){return draft;}
        return draft with{Definition=draft.Definition with{Database=renamed},Revision=checked(draft.Revision+1)};
    }

    internal IEnumerable<Draft> DraftHeaders(){
        var drafts=new List<Draft>();
        Dictionary<string,string?>? names=null;
        foreach(var (_,file) in this.DraftFiles(this.DraftRoot)){
            if(file.QueryDatabaseId is null||this.Read<DefinitionVersion>("active",file.Row.DatabaseId) is not null){drafts.Add(file.Draft!);}
            else if(this.CurrentDraft(file,names:names??=new(StringComparer.Ordinal)) is{} draft){drafts.Add(draft);}
        }
        foreach(var draft in drafts){yield return draft;}
        // A deletion marker also represents a pending change when no working source exists.
        foreach(var version in this.PlacementRecords<DefinitionVersion>("active").Where(item=>item.Definition.Kind==DefinitionKind.Database&&this.HasDeletionMarker(item.Database))){
            if(!drafts.Any(draft=>draft.Definition.Id==version.Definition.Id)){yield return this.MarkerDraft(LocalOwnerIdentity.Capture().Account().Name,version);}
        }
    }

    private static string ReadDraftBody(string path,StoredDraft expected){
        using var reader=OpenDraft(path);
        if(expected.Plain){return reader.ReadToEnd();}
        var header=ParseDraftHeader(reader.ReadLine(),path,reader);
        if(header.Row!=expected.Row||header.SourceHash!=expected.SourceHash||header.Editing!=expected.Editing||header.QueryDatabaseId!=expected.QueryDatabaseId){
            throw new ManagementException("Conflict","下書きの管理コメントが更新されました。"+path);
        }
        // 複数ファイル形式では全ソースが管理コメント内にあり、追記の所属先を決められない。
        if(header.UnexpectedBody){
            throw new ManagementException("Conflict","管理コメントの下に追記があります。追記を別の場所に退避し、管理コメントだけに戻してから開き直してください。"+path);
        }
        return reader.ReadToEnd();
    }

    private static void CheckDraftReplacement((string Path,StoredDraft File) entry,string? expectedHash){
        var body=ReadDraftBody(entry.Path,entry.File);
        if(expectedHash is not null&&DraftHash(body)!=expectedHash){
            throw new ManagementException("Conflict","VS Codeで保存した変更があります。DBを開き直してください。"+entry.Path);
        }
    }

    internal Draft? ReadDraft(string owner,string id,bool refresh=false,Action<Definition?,DefinitionVersion?>? authorize=null){
        var selected=this.FindDraftFile(owner,id);
        var active=this.Read<DefinitionVersion>("active",id);
        if(selected is not{} entry){
            authorize?.Invoke(null,active);
            return active is not null&&active.Definition.Kind==DefinitionKind.Database&&this.HasDeletionMarker(active.Database)?this.MarkerDraft(owner,active):null;
        }
        var current=active is not null?entry.File.Draft!:this.CurrentDraft(entry.File)??throw new ManagementException("NotFound","下書きの所属DBが見つかりません。");
        authorize?.Invoke(current.Definition,active);
        var (draft,hash)=LoadDraft(entry,active,current);
        if(refresh&&!entry.File.Plain&&(current.Revision!=entry.File.Row.DraftRevision||hash!=entry.File.SourceHash||entry.File.DatabaseChange!=draft.DatabaseChange||
            active is not null&&!entry.File.Editing&&draft.Definition.Kind==DefinitionKind.Database&&!SameDraftPath(entry.Path,this.DraftPath(draft,active.Database,IsLocalDraft(entry.Path))))){
            this.WriteDraftFile(draft,entry,replaceHash:hash,queryDatabaseId:entry.File.QueryDatabaseId);
        }
        return draft;
    }

    private static (Draft Draft,string? SourceHash) LoadDraft((string Path,StoredDraft File) entry,DefinitionVersion? active,Draft draft){
        if(draft.Definition.Id!=entry.File.Row.DatabaseId||Normalize(draft.Owner)!=Normalize(entry.File.Row.Owner)){
            throw new InvalidDataException("下書きのDB IDまたは所有者が一致しません。"+entry.Path);
        }
        if(draft.DatabaseChange is{ExpectedName:not null} change&&active is not null&&change.ExpectedName!=active.Database){
            draft=draft with{DatabaseChange=change with{ExpectedName=active.Database}};
        }
        var hash=entry.File.SourceHash;
        var text=ReadDraftBody(entry.Path,entry.File);
        if(hash is not null&&draft.Definition.Source.Files is [var source]){
            hash=DraftHash(text);
            draft=draft with{Definition=draft.Definition with{Source=draft.Definition.Source with{Files=[source with{Text=text}]}}};
            if(hash!=entry.File.SourceHash){draft=draft with{Revision=checked(draft.Revision+1),SavedAt=DateTimeOffset.UtcNow};}
        }
        return(draft,hash);
    }

    private static bool IsLocalDraft(string path)=>Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path)))!="users";

    internal static bool IsPlainDatabase(Definition definition)=>
        ManagedDatabaseFiles.HasLayout(definition)&&
        !ExternalTransferService.IsImportedDefinition(definition)&&
        definition.Source.References.Length==0&&(definition.Source.Defines?.Length??0)==0;

    private string DeletionPath(string name)=>Path.Combine(this.DraftRoot,name+".delete");
    internal bool HasDeletionMarker(string name){
        if(!ManagementPlacement.IsEntryName(name)){return false;}
        var path=this.DeletionPath(name);
        ManagedFiles.CheckLinks(path);
        return File.Exists(path)&&new FileInfo(path).Length==0;
    }
    internal void SetDeletionMarker(string name,bool pending){
        this.RequireWritable();
        if(!ManagementPlacement.IsEntryName(name)){throw new ManagementException("Validation","削除予定を保存できないDB名です。"+name);}
        var path=this.DeletionPath(name);
        ManagedFiles.CheckLinks(path);
        var existing=new FileInfo(path);
        if(existing.Exists&&existing.Length!=0){
            if(pending){throw new ManagementException("Conflict","削除予定のファイルは空である必要があります。"+path);}
            return;
        }
        if(pending){
            Directory.CreateDirectory(this.DraftRoot);
            if(!existing.Exists){ManagedFiles.Atomic(path,"");}
        }else{File.Delete(path);}
    }

    private static StoredDraft PlainState(Draft draft,string hash,bool editing)=>
        new(new(draft.Definition.Id,draft.Owner,draft.BaseVersion,draft.Revision,
            draft.DatabaseChange is{Delete:true}?"Delete":draft.BaseVersion==0?"Create":draft.DatabaseChange?.NewName is not null?"Rename":"Edit",
            draft.SavedAt),hash,draft.DatabaseChange,draft,editing){Plain=true};

    private Draft MarkerDraft(string owner,DefinitionVersion published){
        var previous=this.plainDrafts.Values.FirstOrDefault(item=>item.Row.DatabaseId==published.Definition.Id&&
            Normalize(item.Row.Owner)==Normalize(owner)&&item.Row.BaseVersion==published.Version&&item.DatabaseChange is{Delete:true});
        return previous?.Draft??new(published.Definition with{Migration=null},owner,checked((published.AppliedDraftRevision??0)+1),
            published.Version,File.GetLastWriteTimeUtc(this.DeletionPath(published.Database))){DatabaseChange=new(published.Database,Delete:true)};
    }

    private StoredDraft? PlainDraft(string path,string text){
        this.plainDrafts.TryGetValue(path,out var previous);
        var stem=Path.GetFileNameWithoutExtension(path);
        if(!DatabaseDesigner.IsManagedDatabaseName(stem)){return null;}
        var versions=this.PlacementRecords<DefinitionVersion>("active").Where(item=>IsPlainDatabase(item.Definition)&&this.IsPresentDatabase(item)).ToArray();
        var published=versions.FirstOrDefault(item=>string.Equals(item.Database,stem,StringComparison.OrdinalIgnoreCase));
        if(published is null){
            var matches=versions.Where(item=>SameDraftPath(item.Definition.Source.Files[0].Path,stem+".cs")).ToArray();
            if(matches.Length>1){throw new ManagementException("Conflict","公開ソースの同名候補を特定できません。"+path+" / "+string.Join(" / ",matches.Select(item=>item.StoragePath)));}
            published=matches.SingleOrDefault()??versions.FirstOrDefault(item=>item.Definition.Id==previous?.Row.DatabaseId);
        }
        var name=DatabaseNamespace(text);
        if(published is null&&previous is null&&name is not null&&!SameDraftPath(stem,name)){return null;}
        var owner=previous?.Row.Owner??PlainDraftOwner(path);
        if(owner is null){return null;}
        var definition=published?.Definition??previous?.Draft?.Definition;
        if(definition is null){
            var salt=0;
            string id;
            do{id="db-"+DraftHash(this.InstanceId.ToString("N")+"\0"+Normalize(owner)+"\0"+stem+"\0"+salt++)[..32].ToLowerInvariant();}
            while(this.Read<string>("retiredDatabase",id) is not null);
            definition=DatabaseDesigner.EmptyManagedDatabase(id,stem);
        }
        var originalName=definition.EntryType.Split('.')[0];
        name??=previous?.Draft?.Definition.EntryType.Split('.')[0]??originalName;
        var basis=previous?.Draft?.Definition??(definition with{Migration=null});
        var file=basis.Source.Files[0] with{Path=name+".cs",Text=text};
        // 追加ファイル：VS Code で編集する所有者の下書きはフォルダから読む。Manager 上の利用者の下書きは元の版のものを引き継ぐ。
        var extras=IsLocalDraft(path)?ManagedDatabaseFiles.Read(Path.GetDirectoryName(path)!,stem):ManagedDatabaseFiles.Extras(basis);
        var edited=basis with{EntryType=name+"."+DatabaseDesigner.ContainerClassName,Source=basis.Source with{Files=[file,..extras]}};
        var publishedExtras=published is null?[]:ManagedDatabaseFiles.Extras(published.Definition);
        if(previous is null&&published is not null&&(text!=published.Definition.Source.Files[0].Text||!ManagedDatabaseFiles.SameExtras(extras,publishedExtras))){
            edited=edited with{Migration=DatabaseDesigner.RecoverTableMigration(published.Definition,edited)};
        }
        var rename=published is not null&&name!=published.Definition.EntryType.Split('.')[0]?name:null;
        var change=published is null?new DatabaseDraftChange(null):
            this.HasDeletionMarker(published.Database)?new DatabaseDraftChange(published.Database,Delete:true){NameBeforeDeletion=rename}:
            rename is not null?new DatabaseDraftChange(published.Database,rename):null;
        var hash=DraftHash(text);
        var revision=previous is null?checked((published?.AppliedDraftRevision??0)+1):
            previous.SourceHash!=hash||previous.DatabaseChange!=change||
            previous.Draft is{} before&&!ManagedDatabaseFiles.SameExtras(ManagedDatabaseFiles.Extras(before.Definition),extras)?checked(previous.Row.DraftRevision+1):previous.Row.DraftRevision;
        if(previous is null&&published is not null&&change is null&&text==published.Definition.Source.Files[0].Text&&ManagedDatabaseFiles.SameExtras(extras,publishedExtras)){
            revision=published.AppliedDraftRevision??0;
        }
        var stored=PlainState(new(edited,owner,revision,previous?.Row.BaseVersion??published?.Version??0,File.GetLastWriteTimeUtc(path)){
            DatabaseChange=change,QueryRenames=previous?.Draft?.QueryRenames
        },hash,previous?.Editing==true);
        this.plainDrafts[path]=stored;
        return stored;
    }

    private static string? DatabaseNamespace(string text){
        var members=CSharpSyntaxTree.ParseText(text,new CSharpParseOptions(LanguageVersion.CSharp14)).GetCompilationUnitRoot().Members;
        var candidates=members.OfType<BaseNamespaceDeclarationSyntax>()
            .Where(item=>item.Name is IdentifierNameSyntax&&item.Members.OfType<ClassDeclarationSyntax>().Any(type=>type.Identifier.ValueText==DatabaseDesigner.ContainerClassName))
            .Select(item=>((IdentifierNameSyntax)item.Name).Identifier.ValueText).Distinct().Take(2).ToArray();
        return candidates is [var name]&&DatabaseDesigner.IsManagedDatabaseName(name)?name:null;
    }

    private static string? PlainDraftOwner(string path){
        if(IsLocalDraft(path)){return LocalOwnerIdentity.Capture().Account().Name;}
        var segment=Path.GetFileName(Path.GetDirectoryName(path))!;
        if(!segment.StartsWith("u-",StringComparison.Ordinal)){return null;}
        try{return new UTF8Encoding(false,true).GetString(Convert.FromHexString(segment.AsSpan(2)));}
        catch(Exception error)when(error is FormatException or DecoderFallbackException){return null;}
    }

    private string SavePlainDraft(Draft draft,DefinitionVersion? active,(string Path,StoredDraft File)? existing,bool local,string? replaceHash,bool? editing){
        SourceEditor.Validate(draft.Definition.Source);
        var isEditing=editing??existing?.File.Editing??false;
        var name=active?.Database??draft.Definition.Database;
        if(isEditing&&existing is{File.Editing:true} opened&&active is not null){
            name=Path.GetFileNameWithoutExtension(opened.Path);
        }
        if(!ManagementPlacement.IsEntryName(name)){throw new ManagementException("Validation","下書きの保存先に使用できないDB名です。"+name);}
        var directory=Path.Combine(this.DraftRoot,name);
        if(!local){directory=Path.Combine(directory,"users","u-"+Convert.ToHexString(Encoding.UTF8.GetBytes(Normalize(draft.Owner))));}
        var destination=Path.Combine(directory,name+".cs");
        ManagedFiles.CheckLinks(destination);
        if(File.Exists(destination)&&(existing is null||!SameDraftPath(destination,existing.Value.Path))){
            throw new ManagementException("Conflict","下書きの保存先を別のDBまたは所有者が使用中です。"+destination);
        }
        if(existing is{} old){CheckDraftReplacement(old,replaceHash);}
        var text=draft.Definition.Source.Files[0].Text;
        var extras=ManagedDatabaseFiles.Extras(draft.Definition);
        var activeExtras=active is null?[]:ManagedDatabaseFiles.Extras(active.Definition);
        if(existing is not null||isEditing||active is null||text!=active.Definition.Source.Files[0].Text||!ManagedDatabaseFiles.SameExtras(extras,activeExtras)){
            if(local){
                // 追加ファイルは VS Code が書く。Manager は無いものを書き出すだけで、ディスク上の中身と食い違う保存は拒否する。
                var sameDirectory=existing is{} current&&SameDraftPath(Path.GetDirectoryName(current.Path)!,directory);
                if(sameDirectory&&!ManagedDatabaseFiles.SameExtras(ManagedDatabaseFiles.Read(directory,name),extras)){
                    throw new ManagementException("Conflict","VS Codeで保存した追加ファイルの変更があります。DBを開き直してください。"+directory);
                }
                ManagedDatabaseFiles.WriteMissing(directory,extras);
            }
            Directory.CreateDirectory(directory);
            if(!File.Exists(destination)||File.ReadAllText(destination)!=text){ManagedFiles.Atomic(destination,text);}
        }
        this.plainDrafts[destination]=PlainState(draft,DraftHash(text),isEditing);
        if(existing is{} previous&&!SameDraftPath(destination,previous.Path)){
            if(local&&previous.File.Draft is{} moved){ManagedDatabaseFiles.RemoveUnchanged(Path.GetDirectoryName(previous.Path)!,ManagedDatabaseFiles.Extras(moved.Definition));}
            RemoveDraftFile(previous.Path);
            this.plainDrafts.Remove(previous.Path);
        }
        return destination;
    }

    internal bool HasDraftChanges(Draft draft)=>HasDraftChanges(draft,this.Read<DefinitionVersion>("active",draft.Definition.Id));

    internal bool CanSaveDatabaseDeletionMarkerOnly(Draft draft,DefinitionVersion active){
        if(draft.Definition.Kind!=DefinitionKind.Database||draft.BaseVersion!=active.Version
            ||this.FindDraftFile(draft.Owner,draft.Definition.Id) is not null
            ||HasDraftChanges(draft with{DatabaseChange=null},active)){return false;}
        return draft.DatabaseChange switch{
            {Delete:true,NameBeforeDeletion:null}=>draft.Revision==checked((active.AppliedDraftRevision??0)+1),
            null=>this.HasDeletionMarker(active.Database),
            _=>false
        };
    }

    private static bool HasDraftChanges(Draft draft,DefinitionVersion? active){
        if(active is null||draft.DatabaseChange is not null||draft.QueryRenames is {Length:>0}){return true;}
        var current=active.Definition;
        var saved=draft.Definition;
        var hash=(saved with{Source=saved.Source with{Revision=current.Source.Revision}}).Hash();
        return hash!=current.Hash()&&hash!=(current with{Migration=null}).Hash();
    }

    internal bool IsEditingDraft(string owner,string id)=>this.FindDraftFile(owner,id)?.File.Editing==true;

    internal void FinishPublishedDraft(Draft draft,bool local=false,string? confirmedSourceHash=null){
        if(this.FindDraftFile(draft.Owner,draft.Definition.Id) is{} previous&&previous.File.Plain&&
            this.Read<DefinitionVersion>("active",draft.Definition.Id) is{} published){
            var renamed=!SameDraftPath(Path.GetFileNameWithoutExtension(previous.Path),published.Database);
            var text=ReadDraftBody(previous.Path,previous.File);
            var hash=DraftHash(text);
            if(confirmedSourceHash is not null&&confirmedSourceHash!=hash){
                var retained=draft with{
                    Definition=ManagedDatabaseFiles.HasLayout(draft.Definition)?ManagedDatabaseFiles.WithPrimaryText(draft.Definition,text)
                        :draft.Definition with{Source=draft.Definition.Source with{Files=[draft.Definition.Source.Files[0] with{Text=text}]}},
                    Revision=checked(Math.Max(draft.Revision,previous.File.Row.DraftRevision)+1)
                };
                this.SavePlainDraft(retained,published,previous,IsLocalDraft(previous.Path),hash,editing:!renamed&&previous.File.Editing);
                return;
            }
            if(!renamed&&(previous.File.Editing||this.HasDraftChanges(draft))){
                this.SavePlainDraft(draft,published,previous,IsLocalDraft(previous.Path),hash,editing:null);
            }else{
                this.DeleteDraftFile(draft.Owner,draft.Definition.Id,hash);
            }
            return;
        }
        if(draft.Definition.Kind!=DefinitionKind.Database||this.IsEditingDraft(draft.Owner,draft.Definition.Id)||this.HasDraftChanges(draft)){
            this.SaveDraftFile(draft,local);
        }else{
            this.DeleteDraftFile(draft.Owner,draft.Definition.Id);
        }
    }

    internal bool EndDraftEditing(string owner,string id){
        if(this.FindDraftFile(owner,id) is not{} entry||!entry.File.Editing){return this.ReadDraft(owner,id) is not null;}
        var draft=this.ReadDraft(owner,id,refresh:true)!;
        if(!this.HasDraftChanges(draft)){
            this.DeleteDraftFile(owner,id);
            return false;
        }
        this.SaveDraftFile(draft,editing:false);
        return true;
    }

    private string DraftPath(Draft draft,string name,bool local){
        if(draft.Definition.Kind==DefinitionKind.Query){return Path.Combine(this.DraftRoot,".queries","users",DraftHash(Normalize(draft.Owner)+"\0"+draft.Definition.Id),"Draft.cs");}
        if(!ManagementPlacement.IsEntryName(name)){throw new ManagementException("Validation","下書きの保存先に使用できないDB名です。"+name);}
        var directory=Path.Combine(this.DraftRoot,name);
        return local?Path.Combine(directory,name+".cs"):Path.Combine(directory,"users",DraftHash(Normalize(draft.Owner)),name+".cs");
    }

    internal string SaveDraftFile(Draft draft,bool local=false,string? replaceHash=null,bool? editing=null)=>
        this.WriteDraftFile(draft,this.FindDraftFile(draft.Owner,draft.Definition.Id),local,replaceHash,editing);

    /// <summary>下書きのファイルは管理情報の取引を通らないので、「読み取りだけの確認」の間は、ここで断る。</summary>
    private void RequireWritable(){
        if(this.WriteRefusal is {} refusal){
            throw new ManagementException("ReadOnly",refusal);
        }else{
        }
    }
    private string WriteDraftFile(Draft draft,(string Path,StoredDraft File)? existing,bool local=false,string? replaceHash=null,bool? editing=null,string? queryDatabaseId=null){
        this.RequireWritable();
        var previousPath=existing?.Path;
        if(existing is{} found){local=IsLocalDraft(found.Path);replaceHash??=found.File.SourceHash;}
        var active=this.Read<DefinitionVersion>("active",draft.Definition.Id);
        if(draft.DatabaseChange?.RelationalSource is null&&(IsPlainDatabase(draft.Definition)||existing?.File.Plain==true)){
            if((draft.DatabaseChange?.NewName??draft.DatabaseChange?.NameBeforeDeletion) is{} renamed&&
                draft.Definition.EntryType!=renamed+"."+DatabaseDesigner.ContainerClassName){
                draft=draft with{Definition=DatabaseDesigner.PrepareManagedDatabase(draft.Definition,renamed)};
            }
            return this.SavePlainDraft(draft,active,existing,local,replaceHash,editing);
        }
        var pending=HasDraftChanges(draft,active);
        var isEditing=editing??existing?.File.Editing??false;
        var name=active?.Database??draft.Definition.Database;
        if(previousPath is not null&&isEditing&&draft.Definition.Kind==DefinitionKind.Database){
            name=Path.GetFileNameWithoutExtension(previousPath);
        }
        var record=Path.GetFullPath(this.DraftPath(draft,name,local));
        ManagedFiles.CheckLinks(record);
        var before=existing is{} same&&SameDraftPath(record,same.Path)?same.File:ReadDraftFile(record);
        if(before is not null&&(before.Row.DatabaseId!=draft.Definition.Id||Normalize(before.Row.Owner)!=Normalize(draft.Owner))){
            throw new ManagementException("Conflict","下書きの保存先を別のDBまたは所有者が使用中です。"+record);
        }
        SourceEditor.Validate(draft.Definition.Source);
        var directory=Path.GetDirectoryName(record)!;
        Directory.CreateDirectory(directory);
        var external=draft.Definition.Source.Files.Length==1;
        var text=external?draft.Definition.Source.Files[0].Text:null;
        var hash=text is null?null:DraftHash(text);
        if(existing is{} old){CheckDraftReplacement(old,replaceHash);}
        var payload=external?draft with{Definition=draft.Definition with{Source=draft.Definition.Source with{
            Files=[draft.Definition.Source.Files[0] with{Text=""}]
        }}}:draft;
        var row=new DraftFileRow(draft.Definition.Id,draft.Owner,draft.BaseVersion,draft.Revision,
            !pending?"Published":draft.DatabaseChange is{Delete:true}?"Delete":draft.BaseVersion==0?"Create":draft.DatabaseChange?.NewName is not null?"Rename":"Edit",draft.SavedAt);
        if(active is not null||draft.Definition.Kind!=DefinitionKind.Query){queryDatabaseId=null;}
        else if(queryDatabaseId is null){
            queryDatabaseId=existing is{} prior&&prior.File.Draft!.Definition.Database==draft.Definition.Database&&prior.File.QueryDatabaseId is{} bound
                ?bound:this.FindDatabase(draft.Definition.Database)?.Definition.Id;
        }
        var content=DraftHeader+JsonSerializer.Serialize(new StoredDraft(row,hash,draft.DatabaseChange,payload,isEditing,queryDatabaseId),ManagementJson.Options)
            +"\n"+text;
        if(!File.Exists(record)||File.ReadAllText(record)!=content){ManagedFiles.Atomic(record,content);}
        if(previousPath is not null&&!SameDraftPath(record,previousPath)){RemoveDraftFile(previousPath);}
        return record;
    }

    private static void RemoveDraftFile(string path){
        File.Delete(path);
        var directory=Path.GetDirectoryName(path)!;
        if(!TryRemoveEmptyDraftDirectory(directory)){return;}
        var users=Path.GetDirectoryName(directory)!;
        if(Path.GetFileName(users)=="users"&&TryRemoveEmptyDraftDirectory(users)){
            _=TryRemoveEmptyDraftDirectory(Path.GetDirectoryName(users)!);
        }
    }

    private static bool TryRemoveEmptyDraftDirectory(string directory){
        if(Directory.EnumerateFileSystemEntries(directory).Any()){return false;}
        try{Directory.Delete(directory);return true;}
        catch(IOException error) when(OperatingSystem.IsWindows()&&(error.HResult&0xffff) is 32 or 33){
            // VS Code may still be watching the directory after the draft file has been deleted.
            return false;
        }
    }

    private void PruneEmptyDraftDirectories(){
        var root=new DirectoryInfo(this.DraftRoot);
        if(!root.Exists||(root.Attributes&FileAttributes.ReparsePoint)!=0){return;}
        foreach(var directory in root.EnumerateDirectories()){
            if((directory.Attributes&FileAttributes.ReparsePoint)==0){_=TryRemoveEmptyDraftDirectory(directory.FullName);}
        }
    }

    internal void DeleteDraftFile(string owner,string id,string? expectedHash=null){
        this.RequireWritable();
        if(this.FindDraftFile(owner,id) is not{} entry){return;}
        CheckDraftReplacement(entry,expectedHash??entry.File.SourceHash);
        if(entry.File.Plain&&IsLocalDraft(entry.Path)&&entry.File.Draft is{} removed){
            ManagedDatabaseFiles.RemoveUnchanged(Path.GetDirectoryName(entry.Path)!,ManagedDatabaseFiles.Extras(removed.Definition));
        }
        RemoveDraftFile(entry.Path);
        this.plainDrafts.Remove(entry.Path);
    }

    internal void RenameUnpublishedQueryDrafts(string oldName,string newName){
        if(oldName!=newName){this.RenameUnpublishedQueryDrafts(new Dictionary<string,string>(StringComparer.Ordinal){{oldName,newName}});}
    }

    private void RenameUnpublishedQueryDrafts(Dictionary<string,string> renames){
        if(renames.Count==0){return;}
        // 入口の交換や連続した改名でも、書き換え前の所属から一度だけ移す。
        var files=this.DraftFiles(this.DraftRoot).ToLookup(entry=>(Normalize(entry.File.Row.Owner),entry.File.Row.DatabaseId));
        var names=new Dictionary<string,string?>(StringComparer.Ordinal);
        foreach(var group in files){
            foreach(var entry in group){
                var definition=entry.File.Draft!.Definition;
                if(definition.Kind!=DefinitionKind.Query||!renames.TryGetValue(definition.Database,out var name)||
                    this.Read<DefinitionVersion>("active",definition.Id) is not null){continue;}
                if(group.Count()>1){throw DuplicateDraft(group.First().Path,group.ElementAt(1).Path);}
                // 所属はIDから解決できる。外部追記のあるファイルは保全し、開いたときに競合を伝える。
                if(entry.File.UnexpectedBody&&entry.File.QueryDatabaseId is not null){continue;}
                if(this.CurrentDraft(entry.File,name,names) is not{} current||current.Definition.Database==definition.Database){continue;}
                var (draft,hash)=LoadDraft(entry,null,current);
                this.WriteDraftFile(draft with{SavedAt=DateTimeOffset.UtcNow},entry,replaceHash:hash,queryDatabaseId:entry.File.QueryDatabaseId);
            }
        }
    }
}
