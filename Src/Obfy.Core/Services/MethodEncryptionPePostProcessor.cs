using Obfy.Core.Pipeline;
using Obfy.Core.Utilities;

namespace Obfy.Core.Services;

public sealed class MethodEncryptionPePostProcessor : IPePostProcessor
{
    public int Order => 10;

    public void Process(string pePath, PipelineContext context)
    {
        if (context.MethodEncryptionMetadata is null)
            return;

        var retainForPacker = context.MethodEncryptionMetadata.IsJitHook &&
                              context.Settings.Packing.Enabled &&
                              context.Settings.Packing.IsNativeWin64;
        try
        {
            MethodBodyPeEncryptor.Encrypt(pePath, context.MethodEncryptionMetadata);
        }
        catch
        {
            context.MethodEncryptionMetadata.ClearMasterKey();
            throw;
        }
        finally
        {
            if (!retainForPacker)
                context.MethodEncryptionMetadata.ClearMasterKey();
        }
    }
}
