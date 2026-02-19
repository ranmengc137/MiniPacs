using FellowOakDicom;

namespace MiniPacs.Scp.Services;

// -----------------------------------------------------------------------------
// INTERFACE SEGREGATION PRINCIPLE (ISP)
// -----------------------------------------------------------------------------
// Instead of one giant "IStorageService" that does everything, we split it into:
// - IBlobStorageService: Handles raw bytes (S3, Disk).
// - IMetadataService: Handles structured data (SQL, NoSQL).
// This makes the code easier to mock, test, and swap implementations later.

public interface IBlobStorageService
{
    /// <summary>
    /// Uploads the raw DICOM file to object storage.
    /// </summary>
    Task UploadFileAsync(DicomFile file, string storagePath, CancellationToken cancellationToken);
}

public interface IMetadataService
{
    /// <summary>
    /// Extracts and saves key tags (PatientID, StudyUID) to a relational database.
    /// </summary>
    Task SaveMetadataAsync(DicomDataset dataset, CancellationToken cancellationToken);
}

/// <summary>
/// THE ORCHESTRATOR (FACADE PATTERN)
/// 
/// This class acts as a high-level manager.
/// It doesn't know *how* to save to S3 or Postgres.
/// It only knows *that* both must succeed for the operation to be valid.
/// </summary>
public class PacsOrchestrator
{
    private readonly IBlobStorageService _blobStorage;
    private readonly IMetadataService _metadataStorage;
    private readonly ILogger<PacsOrchestrator> _logger;

    public PacsOrchestrator(
        IBlobStorageService blobStorage,
        IMetadataService metadataStorage,
        ILogger<PacsOrchestrator> logger)
    {
        _blobStorage = blobStorage;
        _metadataStorage = metadataStorage;
        _logger = logger;
    }

    /// <summary>
    /// Processes a single DICOM file.
    /// Implements the "Double-Write" strategy for data integrity.
    /// </summary>
    public async Task ProcessDicomFileAsync(DicomFile file, CancellationToken cancellationToken)
    {
        var dataset = file.Dataset;
        
        // Extract the unique identifier for this specific image instance.
        var sopInstanceUid = dataset.GetSingleValue<string>(DicomTag.SOPInstanceUID);
        
        _logger.LogInformation("Orchestrating storage for SOPInstanceUID: {SopInstanceUid}", sopInstanceUid);

        // ---------------------------------------------------------------------
        // 1. DETERMINE STORAGE PATH
        // ---------------------------------------------------------------------
        // Standard PACS hierarchy: Study -> Series -> Instance (Image).
        // Storing files in this structure makes it easier to browse manually if needed.
        var studyUid = dataset.GetSingleValue<string>(DicomTag.StudyInstanceUID);
        var seriesUid = dataset.GetSingleValue<string>(DicomTag.SeriesInstanceUID);
        var path = $"{studyUid}/{seriesUid}/{sopInstanceUid}.dcm";

        // ---------------------------------------------------------------------
        // 2. DOUBLE-WRITE STRATEGY (PARALLEL EXECUTION)
        // ---------------------------------------------------------------------
        // We start both tasks (S3 Upload and DB Insert) simultaneously.
        // This is faster than awaiting them one by one (Sequential).
        
        // Task 1: Upload the physical bits.
        var uploadTask = _blobStorage.UploadFileAsync(file, path, cancellationToken);
        
        // Task 2: Index the metadata so we can search for it later.
        var metaTask = _metadataStorage.SaveMetadataAsync(dataset, cancellationToken);

        // ---------------------------------------------------------------------
        // 3. ATOMICITY CHECK
        // ---------------------------------------------------------------------
        // We wait for BOTH to finish.
        // If EITHER fails (throws exception), 'Task.WhenAll' will throw an exception.
        // This propagates up to 'CStoreScp', which returns a Failure status to the sender.
        // The sender will then retry sending the image later.
        // This ensures we never have a "Ghost Record" (DB entry with no file) 
        // or "Orphan File" (File in S3 with no DB entry).
        await Task.WhenAll(uploadTask, metaTask);
        
        _logger.LogInformation("Successfully processed SOPInstanceUID: {SopInstanceUid}", sopInstanceUid);
    }
}
