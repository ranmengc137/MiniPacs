-- -----------------------------------------------------------------------------
-- MINIPACS POSTGRESQL SCHEMA (DDL)
-- -----------------------------------------------------------------------------
-- This schema defines the structure for indexing DICOM metadata.
-- Use this script to initialize your database.
-- -----------------------------------------------------------------------------

-- 1. Create the main table for indexing images (SOP Instances)
-- We use TEXT for UIDs because they are globally unique OIDs (e.g., 1.2.840...).
CREATE TABLE IF NOT EXISTS pacs_images (
    -- SOPInstanceUID is globally unique per image. 
    -- We use it as the Primary Key to prevent duplicate storage.
    sop_instance_uid TEXT PRIMARY KEY,
    
    -- Series and Study UIDs allow us to group images together.
    series_instance_uid TEXT NOT NULL,
    study_instance_uid TEXT NOT NULL,
    
    -- Patient Information (Extracted from DICOM Tag 0010,0010 and 0010,0020)
    patient_id TEXT DEFAULT 'UNKNOWN',
    patient_name TEXT DEFAULT 'ANONYMOUS',
    
    -- Study Date (DICOM Tag 0008,0020)
    study_date DATE,
    
    -- Audit field for system tracking
    created_at TIMESTAMP WITH TIME ZONE DEFAULT CURRENT_TIMESTAMP
);

-- 2. Performance Indexes
-- PACS systems frequently query by StudyInstanceUID to retrieve all images in a scan.
CREATE INDEX IF NOT EXISTS idx_study_uid ON pacs_images(study_instance_uid);

-- Optional: Index by PatientID for searching by patient.
CREATE INDEX IF NOT EXISTS idx_patient_id ON pacs_images(patient_id);
