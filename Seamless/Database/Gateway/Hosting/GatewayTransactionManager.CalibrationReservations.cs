using System.Globalization;
using Seamless.Management.Server;

namespace Seamless.Database.Gateway.Hosting;

public sealed partial class GatewayTransactionManager{
    internal static string CatalogDefinitionId(int databaseId)=>"db:"+databaseId.ToString(CultureInfo.InvariantCulture);

    internal PublishedCalibrationReservation[] ReadPublishedCalibrationReservations(){
        lock(this.gate){
            this.EnsureReady();
            return this.published.OrderBy(static item=>item.Key).Select(static item=>{
                var publication=item.Value;
                return new PublishedCalibrationReservation(1,CatalogDefinitionId(item.Key),
                    publication.State.Current.Epoch,publication.Prepared.Artifact.Sha256);
            }).ToArray();
        }
    }
}
