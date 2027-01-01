#if (sample == "none")
namespace SeamlessDbApp.Schema;
public sealed partial class ApplicationDatabase(Seamless.Database.DatabaseContainerOptions options):Seamless.Database.DatabaseContainer(options);
#endif
