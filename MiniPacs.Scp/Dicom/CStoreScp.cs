using FellowOakDicom;
using FellowOakDicom.Network;
using MiniPacs.Scp.Services;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;

namespace MiniPacs.Scp.Dicom;

/// <summary>
/// This class represents the Service Class Provider (SCP) implementation.
/// In DICOM terms:
/// - SCU (Service Class User) = The Client (e.g., CT Scanner, MRI, or another PACS sending images).
/// - SCP (Service Class Provider) = The Server (Us, receiving images).
/// 
/// We inherit from 'DicomService', which handles the low-level TCP byte stream parsing.
/// We implement interfaces to tell fo-dicom which DICOM services we support:
/// - IDicomCStoreProvider: We accept image storage requests.
/// - IDicomCEchoProvider: We accept "ping" requests (Verification).
/// </summary>
public class CStoreScp : DicomService, IDicomCStoreProvider, IDicomCEchoProvider, IDicomServiceProvider
{
    // -------------------------------------------------------------------------
    // OBSERVABILITY: DISTRIBUTED TRACING
    // -------------------------------------------------------------------------
    // 'ActivitySource' is part of OpenTelemetry. It creates "Spans" of time.
    // We define a static source so we can start a new trace activity whenever 
    // a request comes in. This lets us visualize the duration in tools like Jaeger.
    private static readonly ActivitySource ActivitySource = new("MiniPacs.Scp");

    private readonly PacsOrchestrator _orchestrator;
    private readonly ILogger _logger;

    /// <summary>
    /// Constructor Injection via Dependency Injection (DI).
    /// When a modality connects, fo-dicom creates a NEW instance of this class.
    /// The DI container injects the dependencies we need.
    /// </summary>
    /// <param name="stream">The raw network stream (TCP socket wrapper).</param>
    /// <param name="fallbackEncoding">Text encoding (e.g., ASCII) if the DICOM file doesn't specify one.</param>
    /// <param name="logger">Standard .NET logger.</param>
    /// <param name="dependencies">Internal fo-dicom dependencies.</param>
    /// <param name="orchestrator">Our business logic service.</param>
    public CStoreScp(
        INetworkStream stream, 
        System.Text.Encoding fallbackEncoding, 
        ILogger logger,
        DicomServiceDependencies dependencies,
        PacsOrchestrator orchestrator) 
        : base(stream, fallbackEncoding, logger, dependencies)
    {
        _orchestrator = orchestrator;
        _logger = logger;
    }

    /// <summary>
    /// Step 1: The Association Negotiation (Handshake).
    /// Before sending data, the SCU (Client) sends an "Association Request".
    /// It says: "I want to send you MR Images using JPEG Lossless compression. Do you accept?"
    /// We must reply with what we accept.
    /// </summary>
    public Task OnReceiveAssociationRequestAsync(DicomAssociation association)
    {
        // Loop through every "Presentation Context" (a proposed capability)
        foreach (var pc in association.PresentationContexts)
        {
            // 1. Verification (C-ECHO)
            // The client asks: "Can I ping you?"
            if (pc.AbstractSyntax == DicomUID.Verification)
            {
                // We accept pings.
                // ImplicitVRLittleEndian is the default, uncompressed DICOM transfer syntax.
                pc.AcceptTransferSyntaxes(DicomTransferSyntax.ImplicitVRLittleEndian);
            }
            // 2. Storage (C-STORE)
            // The client asks: "Can I store an image?" (StorageCategory != None)
            else if (pc.AbstractSyntax.StorageCategory != DicomStorageCategory.None)
            {
                // Accept whatever transfer syntaxes the SCU proposed for this storage SOP Class.
                // This avoids negotiation failures when modalities send compressed syntaxes
                // (for example JPEG/J2K), which often show up on the sender as "DIMSE Failed to send message".
                var proposedTransferSyntaxes = pc.GetTransferSyntaxes().ToArray();
                pc.AcceptTransferSyntaxes(proposedTransferSyntaxes);
            }
            else
            {
                // Be explicit for unsupported abstract syntaxes so association diagnostics are clear.
                pc.SetResult(DicomPresentationContextResult.RejectAbstractSyntaxNotSupported);
            }

            _logger.LogInformation(
                "PC negotiation: AbstractSyntax={AbstractSyntax} Result={Result} AcceptedTS={AcceptedTransferSyntax}",
                pc.AbstractSyntax.UID,
                pc.Result,
                pc.AcceptedTransferSyntax?.UID.UID ?? "none");
        }

        // Send the "Association Accept" response back to the client.
        // If we rejected everything, the client would disconnect.
        return SendAssociationAcceptAsync(association);
    }

    /// <summary>
    /// Called when the client politely says "Goodbye" (Release Request).
    /// </summary>
    public Task OnReceiveAssociationReleaseRequestAsync()
    {
        return SendAssociationReleaseResponseAsync();
    }

    /// <summary>
    /// Called when the connection is abruptly cut (Network error, or client crash).
    /// </summary>
    public void OnReceiveAbort(DicomAbortSource source, DicomAbortReason reason)
    {
        _logger.LogError("Association aborted by {Source} with reason {Reason}", source, reason);
    }

    public void OnConnectionClosed(Exception exception)
    {
        if (exception != null)
        {
            _logger.LogError(exception, "Connection closed with error");
        }
    }

    /// <summary>
    /// Step 2: The C-STORE Request (The actual image upload).
    /// This method is called ONCE for EACH image received.
    /// If a CT scan has 1000 slices, this is called 1000 times.
    /// </summary>
    /// <param name="request">Contains the DICOM Dataset (Metadata + Pixel Data).</param>
    /// <returns>A response indicating Success or Failure.</returns>
    public async Task<DicomCStoreResponse> OnCStoreRequestAsync(DicomCStoreRequest request)
    {
        // ---------------------------------------------------------------------
        // 1. START TRACING
        // ---------------------------------------------------------------------
        // We start a new "Activity" (Span) for this specific image upload.
        // This generates a unique TraceId that we can follow through logs and storage.
        using var activity = ActivitySource.StartActivity("C-STORE Request");
        
        // Extract key identifiers (UIDs) from the dataset.
        // DICOM uses UIDs (Unique Identifiers) which are globally unique OIDs (e.g., 1.2.840.10008...)
        var studyUid = request.Dataset.GetSingleValueOrDefault(DicomTag.StudyInstanceUID, "UNKNOWN");
        var sopInstanceUid = request.Dataset.GetSingleValueOrDefault(DicomTag.SOPInstanceUID, "UNKNOWN");
        
        // Add tags to the OpenTelemetry span. These become searchable fields in the tracing UI.
        activity?.SetTag("dicom.study_uid", studyUid);
        activity?.SetTag("dicom.sop_instance_uid", sopInstanceUid);
        
        // ---------------------------------------------------------------------
        // 2. STRUCTURED LOGGING SCOPE
        // ---------------------------------------------------------------------
        // 'BeginScope' pushes properties onto the logging stack.
        // ANY log message written inside this 'using' block will automatically have
        // StudyInstanceUID, SOPInstanceUID, and TraceId attached to it.
        // This eliminates the need to manually concatenate these IDs into every log string.
        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["StudyInstanceUID"] = studyUid,
            ["SOPInstanceUID"] = sopInstanceUid,
            ["TraceId"] = activity?.TraceId.ToString() ?? "no-trace",
            ["RemoteHost"] = Association.RemoteHost // Who sent this?
        }))
        {
            _logger.LogInformation("Received C-STORE request for SOP: {SopInstanceUid}", sopInstanceUid);

            try
            {
                // Wrap the received Dataset in a DicomFile.
                // DicomDataset = The key-value pairs (Patient Name, Pixels).
                // DicomFile = Dataset + File Meta Information (Transfer Syntax, Implementation Class).
                // We need the File Meta Info for valid storage on disk/S3.
                var file = new DicomFile(request.Dataset);
                
                // Create a timeout mechanism. If processing takes > 30s, we cancel to free up resources.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                
                // -----------------------------------------------------------------
                // 3. DELEGATE TO BUSINESS LOGIC
                // -----------------------------------------------------------------
                // The Scp class should only handle networking.
                // We delegate the "Save to Disk/DB" logic to the Orchestrator.
                await _orchestrator.ProcessDicomFileAsync(file, cts.Token);

                // If successful, mark the trace as OK.
                activity?.SetStatus(ActivityStatusCode.Ok);

                // Return "Success" (0x0000) to the sender. 
                // Only NOW does the sender assume the image is safe.
                return new DicomCStoreResponse(request, DicomStatus.Success);
            }
            catch (Exception ex)
            {
                // If anything fails (S3 down, DB down), we mark trace as Error.
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                
                _logger.LogError(ex, "Failed to process C-STORE request for SOP: {SopInstanceUid}", sopInstanceUid);
                
                // Return "ProcessingFailure" (0x0110).
                // The sender will likely queue this image and retry later.
                return new DicomCStoreResponse(request, DicomStatus.ProcessingFailure);
            }
        }
    }

    /// <summary>
    /// Handles errors that occur specifically during the C-STORE parsing (e.g., malformed DICOM).
    /// </summary>
    public Task OnCStoreRequestExceptionAsync(string tempFileName, Exception e)
    {
        _logger.LogError(e, "Error processing C-STORE request");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Step 3: The C-ECHO Request (Verification).
    /// Used by admins to "Test Connection".
    /// </summary>
    public Task<DicomCEchoResponse> OnCEchoRequestAsync(DicomCEchoRequest request)
    {
        _logger.LogInformation("Received C-ECHO request");
        return Task.FromResult(new DicomCEchoResponse(request, DicomStatus.Success));
    }
}
