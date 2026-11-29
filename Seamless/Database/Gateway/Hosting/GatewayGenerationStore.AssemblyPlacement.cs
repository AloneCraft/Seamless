using System.Globalization;
using System.Text.Json;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class GatewayGenerationStore{
    private sealed record ActiveAssemblyLocation(Guid Generation,string Sha256);

    private static string AssemblyDatabaseDirectory(int databaseId,DatabaseCatalog catalog){
        var name=catalog.Name;
        // Imported names and unsafe native names use a disjoint, ID-based directory.
        if(catalog.SqlOrigin is not null||name.Length is <1 or >64
            ||name.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='_')
            ||name.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            ||name.Length==4&&(name.StartsWith("COM",StringComparison.OrdinalIgnoreCase)
                ||name.StartsWith("LPT",StringComparison.OrdinalIgnoreCase))&&char.IsAsciiDigit(name[3])){
            return "@"+databaseId.ToString(CultureInfo.InvariantCulture);
        }
        return name;
    }

    private static void StageAssemblyImage(string source,string generationRoot,CancellationToken cancellation){
        var directory=Path.Combine(generationRoot,"staging");
        Directory.CreateDirectory(directory);
        CopyFile(source,Path.Combine(directory,"Database.dll"),cancellation);
    }

    internal void CompleteAssemblyPlacement(GatewayPreparedGeneration prepared,Action<GatewayCommitPhase,int>? probe=null)=>
        this.CompleteAssemblyPlacement(prepared.Reference.DatabaseId,prepared.Schema.Definition,prepared.Artifact,probe);

    private void CompleteAssemblyPlacement(int databaseId,DatabaseCatalog catalog,GeneratedAssemblyArtifact artifact,Action<GatewayCommitPhase,int>? probe){
        if(this.activeAssemblyRoot is not{} root){return;}
        var location=new ActiveAssemblyLocation(Guid.ParseExact(artifact.Id,"N"),artifact.Sha256);
        var dbRoot=Inside(root,AssemblyDatabaseDirectory(databaseId,catalog));
        Directory.CreateDirectory(root);RejectLink(root);
        Directory.CreateDirectory(dbRoot);RejectLink(dbRoot);
        var current=Path.Combine(dbRoot,"Database.dll");
        var registration=Path.Combine(dbRoot,"Database.location");
        var generationRoot=Path.GetDirectoryName(artifact.AssemblyPath)!;
        var staging=Path.Combine(generationRoot,"staging");
        var staged=Path.Combine(staging,"Database.dll");
        ActiveAssemblyLocation? previous=null;
        if(File.Exists(registration)){
            RejectLink(registration);
            using var input=File.OpenRead(registration);
            if(input.Length>4096){throw new InvalidDataException("The current assembly location record is too large.");}
            previous=JsonSerializer.Deserialize<ActiveAssemblyLocation>(input)??throw new InvalidDataException("Missing current assembly location.");
        }
        if(previous==location){
            RequireImage(current,location.Sha256);
            // Keep the generation-bound path stable for native compilation and existing load contexts.
            if(!File.Exists(artifact.AssemblyPath)){CopyFile(current,artifact.AssemblyPath,CancellationToken.None);}
            CleanAssemblyStage(staging);
            return;
        }

        probe?.Invoke(GatewayCommitPhase.AssemblyPlacementPending,databaseId);
        if(!Directory.Exists(staging)){
            RequireImage(artifact.AssemblyPath,location.Sha256);
            StageAssemblyImage(artifact.AssemblyPath,generationRoot,CancellationToken.None);
        }
        RejectLink(staging);
        RequireImage(staged,location.Sha256);
        if(!File.Exists(artifact.AssemblyPath)){CopyFile(staged,artifact.AssemblyPath,CancellationToken.None);}
        if(File.Exists(current)){
            RejectLink(current);
            var hash=Hash(current);
            if(hash!=location.Sha256&&hash!=previous?.Sha256){
                throw new InvalidDataException("The database directory contains an unregistered assembly: "+current);
            }
        }
        var temporaryImage=Path.Combine(dbRoot,"Database.install-"+artifact.Id);
        if(File.Exists(temporaryImage)){RejectLink(temporaryImage);File.Delete(temporaryImage);}
        CopyFile(staged,temporaryImage,CancellationToken.None);
        File.Move(temporaryImage,current,overwrite:true);
        RequireImage(current,location.Sha256);
        probe?.Invoke(GatewayCommitPhase.AssemblyPlacedInDatabaseDirectory,databaseId);

        var temporaryRegistration=Path.Combine(dbRoot,"Database.location-"+artifact.Id);
        if(File.Exists(temporaryRegistration)){RejectLink(temporaryRegistration);File.Delete(temporaryRegistration);}
        using(var output=new FileStream(temporaryRegistration,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
            JsonSerializer.Serialize(output,location);output.Flush(true);
        }
        File.Move(temporaryRegistration,registration,overwrite:true);
        probe?.Invoke(GatewayCommitPhase.AssemblyLocationDurable,databaseId);
        CleanAssemblyStage(staging);
    }

    private static void RequireImage(string path,string sha256){
        if(!File.Exists(path)){throw new InvalidDataException("The registered database assembly is missing: "+path);}
        RejectLink(path);
        if(!string.Equals(Hash(path),sha256,StringComparison.Ordinal)){
            throw new InvalidDataException("The registered database assembly does not match its hash: "+path);
        }
    }

    private static void CleanAssemblyStage(string staging){
        if(!Directory.Exists(staging)){return;}
        RejectLink(staging);
        var image=Path.Combine(staging,"Database.dll");
        if(File.Exists(image)){RejectLink(image);File.Delete(image);}
        Directory.Delete(staging);
    }
}
