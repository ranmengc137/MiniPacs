using Amazon.S3;
using Amazon.S3.Model;
using FellowOakDicom;
using Npgsql;
using System.Data;

namespace MiniPacs.Scp.Services;

/// <summary>
/// Handles interaction with S3-compatible object storage (AWS S3, MinIO, etc.).
/// </summary>
public class BlobStorageService : IBlobStorageService
{
    private readonly IAmazonS3 _s3Client;
    private readonly string _bucketName;
    private readonly ILogger<BlobStorageService> _logger;

    public BlobStorageService(IAmazonS3 s3Client, IConfiguration config, ILogger<BlobStorageService> logger)
    {
        _s3Client = s3Client;
        // Best Practice: Never hardcode bucket names. Read from config (appsettings.json or Env Vars).
        _bucketName = config["S3:BucketName"] ?? "mini-pacs-raw";
        _logger = logger;
    }

    public async Task UploadFileAsync(DicomFile file, string storagePath, CancellationToken cancellationToken)
    {
        // ---------------------------------------------------------------------
        // 1. MEMORY MANAGEMENT (STREAMS)
        // ---------------------------------------------------------------------
        // We need to convert the DicomFile object into a stream of bytes to upload.
        // 'using' ensures the MemoryStream is disposed (memory freed) when we are done.
        using var memoryStream = new MemoryStream();
        
        // Asynchronously write the DICOM file to the memory buffer.
        await file.SaveAsync(memoryStream);
        
        // CRITICAL: Reset the stream position to the beginning (0).
        // If we don't, S3 will try to read from the END of the stream and upload 0 bytes.
        memoryStream.Position = 0;

        // ---------------------------------------------------------------------
        // 2. CONSTRUCT S3 REQUEST
        // ---------------------------------------------------------------------
        var putRequest = new PutObjectRequest
        {
            BucketName = _bucketName,
            Key = storagePath, // The full path: study/series/instance.dcm
            InputStream = memoryStream,
            ContentType = "application/dicom" // MIME type helps browsers/viewers identify the file type.
        };
        
        // ---------------------------------------------------------------------
        // 3. METADATA ENRICHMENT
        // ---------------------------------------------------------------------
        // S3 allows attaching custom key-value pairs to the file itself.
        // This is useful for "Serverless" workflows (e.g., an AWS Lambda function 
        // that triggers on upload can read this ID without parsing the whole file).
        putRequest.Metadata.Add("SOPInstanceUID", file.Dataset.GetSingleValue<string>(DicomTag.SOPInstanceUID));

        // Perform the upload.
        var response = await _s3Client.PutObjectAsync(putRequest, cancellationToken);

        // Check for success. S3 returns 200 OK if the write was durable.
        if (response.HttpStatusCode != System.Net.HttpStatusCode.OK)
        {
            _logger.LogError("Failed to upload to S3. Status Code: {StatusCode}", response.HttpStatusCode);
            throw new Exception($"S3 Upload Failed: {response.HttpStatusCode}");
        }

        _logger.LogDebug("Uploaded {Key} to S3", storagePath);
    }
}

/// <summary>
/// Handles interaction with the PostgreSQL database.
/// We use 'Npgsql', the standard ADO.NET provider for Postgres.
/// </summary>
public class MetadataService : IMetadataService
{
    private readonly string _connectionString;
    private readonly ILogger<MetadataService> _logger;

    public MetadataService(IConfiguration config, ILogger<MetadataService> logger)
    {
        _connectionString = config.GetConnectionString("PostgresConnection") 
            ?? throw new ArgumentNullException("PostgresConnection string is missing");
        _logger = logger;
    }

    public async Task SaveMetadataAsync(DicomDataset dataset, CancellationToken cancellationToken)
    {
        // ---------------------------------------------------------------------
        // 1. DATA EXTRACTION
        // ---------------------------------------------------------------------
        // Pull out the fields we want to index.
        // GetSingleValue: Throws exception if missing (Use for mandatory fields like UIDs).
        // GetSingleValueOrDefault: Returns fallback if missing (Use for optional fields like Name).
        var studyUid = dataset.GetSingleValue<string>(DicomTag.StudyInstanceUID);
        var seriesUid = dataset.GetSingleValue<string>(DicomTag.SeriesInstanceUID);
        var sopInstanceUid = dataset.GetSingleValue<string>(DicomTag.SOPInstanceUID);
        var patientId = dataset.GetSingleValueOrDefault(DicomTag.PatientID, "UNKNOWN");
        var patientName = dataset.GetSingleValueOrDefault(DicomTag.PatientName, "ANONYMOUS");
        var studyDate = dataset.GetSingleValueOrDefault(DicomTag.StudyDate, DateTime.MinValue);

        // ---------------------------------------------------------------------
        // 2. SQL QUERY CONSTRUCTION
        // ---------------------------------------------------------------------
        // We use raw SQL for performance and clarity here.
        // KEY CONCEPT: IDEMPOTENCY via 'ON CONFLICT DO NOTHING'.
        // If the modality sends the same image twice (network retry), we don't want to crash.
        // We just ignore the second attempt.
        const string sql = @"
            INSERT INTO pacs_images (sop_instance_uid, series_instance_uid, study_instance_uid, patient_id, patient_name, study_date, created_at)
            VALUES (@sop, @series, @study, @pid, @pname, @sdate, @created)
            ON CONFLICT (sop_instance_uid) DO NOTHING;
        ";

        // ---------------------------------------------------------------------
        // 3. DATABASE EXECUTION (ADO.NET)
        // ---------------------------------------------------------------------
        // 'await using': Asynchronously disposes the connection when done.
        // Always open connections as late as possible and close them as early as possible.
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = new NpgsqlCommand(sql, conn);
        
        // ---------------------------------------------------------------------
        // 4. PREVENTING SQL INJECTION
        // ---------------------------------------------------------------------
        // NEVER concatenate strings into SQL (e.g., "VALUES ('" + patientName + "')").
        // Always use Parameters. The database driver treats the value as data, not executable code.
        cmd.Parameters.AddWithValue("sop", sopInstanceUid);
        cmd.Parameters.AddWithValue("series", seriesUid);
        cmd.Parameters.AddWithValue("study", studyUid);
        cmd.Parameters.AddWithValue("pid", patientId);
        cmd.Parameters.AddWithValue("pname", patientName);
        cmd.Parameters.AddWithValue("sdate", studyDate);
        cmd.Parameters.AddWithValue("created", DateTime.UtcNow);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
        
        _logger.LogDebug("Metadata saved for SOPInstanceUID: {SopInstanceUid}", sopInstanceUid);
    }
}
