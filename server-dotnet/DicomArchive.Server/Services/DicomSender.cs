using FellowOakDicom;
using FellowOakDicom.Network;
using FellowOakDicom.Network.Client;

namespace DicomArchive.Server.Services;

/// <summary>C-STORE SCU shared by the routing queue and the Query/Retrieve SCP (C-MOVE sub-operations).</summary>
public static class DicomSender
{
    public const string RouterCallingAe = "ARCHIVE_SCU";

    /// <summary>
    /// Sends multiple DICOM files on a single association to reduce TCP overhead.
    /// Returns one result per file in the same order as the input list; <paramref name="onResult"/>
    /// is invoked as each response arrives (index, ok, error).
    /// </summary>
    public static async Task<List<(bool Ok, string? Error)>> CStoreBatchAsync(
        List<DicomFile> files, string callingAe, string calledAe, string host, int port,
        Action<int, bool, string?>? onResult = null)
    {
        var results = new (bool Ok, string? Error)[files.Count];
        // Default all to failure in case association fails before any response
        for (int i = 0; i < results.Length; i++)
            results[i] = (false, "No response");

        var client = DicomClientFactory.Create(host, port, false, callingAe, calledAe);
        client.NegotiateAsyncOps();

        for (int i = 0; i < files.Count; i++)
        {
            var index = i; // capture for closure
            var request = new DicomCStoreRequest(files[i]);
            request.OnResponseReceived = (req, response) =>
            {
                results[index] = response.Status == DicomStatus.Success
                    ? (true, null)
                    : (false, $"C-STORE status: {response.Status}");
                onResult?.Invoke(index, results[index].Ok, results[index].Error);
            };
            await client.AddRequestAsync(request);
        }

        try
        {
            await client.SendAsync();
        }
        catch (Exception ex)
        {
            // Mark any entries that didn't get a response as association failure
            for (int i = 0; i < results.Length; i++)
            {
                if (!results[i].Ok && results[i].Error == "No response")
                {
                    results[i] = (false, $"Association failed: {ex.Message}");
                    onResult?.Invoke(i, false, results[i].Error);
                }
            }
        }

        return results.ToList();
    }
}
