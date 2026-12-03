namespace Seamless.Database;

internal sealed record DatabaseCalibrationPosition(Guid WalId,long AppliedLsn,string PlacementHash);
