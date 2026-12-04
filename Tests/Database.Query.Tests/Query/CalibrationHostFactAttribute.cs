namespace Database.Verification.Tests.Calibration;

internal sealed class CalibrationHostFactAttribute:FactAttribute{
    public CalibrationHostFactAttribute(){
        if(!OperatingSystem.IsWindows()||string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"))){
            this.Skip="The fixed profile test requires a Windows processor fingerprint.";
        }
    }
}
