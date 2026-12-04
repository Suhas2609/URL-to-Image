import React, { useEffect, useRef, useState } from 'react';
import { stageImportBatch } from '../services/vehicleApi';

const MAX_FILE_BYTES = 15 * 1024 * 1024; // 15 MB
const MAX_BATCH_BYTES = 50 * 1024 * 1024; // 50 MB
const ALLOWED_EXTENSIONS = ['.xlsx', '.jpg', '.jpeg', '.png', '.webp'];
const EXCLUDED_EXTENSIONS = ['.csv', '.xls'];

export const UPLOAD_STEPS = [
  'Validating & cleaning spreadsheet...',
  'Mapping columns & generating AI descriptions...',
  'Downloading & verifying vehicle images...'
];

function getExtension(fileName) {
  const idx = (fileName || '').lastIndexOf('.');
  return idx >= 0 ? fileName.slice(idx).toLowerCase() : '';
}

function formatFileSize(bytes) {
  if (!bytes || bytes <= 0) return '0 B';
  if (bytes < 1024) return `${bytes} B`;
  const kb = bytes / 1024;
  if (kb < 1024) return `${kb.toFixed(1)} KB`;
  return `${(kb / 1024).toFixed(2)} MB`;
}

export default function UnifiedIngressPanel({ onStagingStart, onStageCompleted, onStagingFailed, disabledExternal = false }) {
  const xlsxInputRef = useRef(null);
  const folderInputRef = useRef(null);

  const [selectionMode, setSelectionMode] = useState('xlsx'); // 'xlsx' | 'folder'
  const [selectedFiles, setSelectedFiles] = useState([]);
  const [urlsText, setUrlsText] = useState('');
  const [isDragging, setIsDragging] = useState(false);
  const [isUploading, setIsUploading] = useState(false);
  const [activeStepIndex, setActiveStepIndex] = useState(0);
  const [validationError, setValidationError] = useState(null);

  useEffect(() => {
    if (!isUploading) {
      setActiveStepIndex(0);
      return;
    }

    const t1 = setTimeout(() => setActiveStepIndex(1), 1200);
    const t2 = setTimeout(() => setActiveStepIndex(2), 2800);
    return () => {
      clearTimeout(t1);
      clearTimeout(t2);
    };
  }, [isUploading]);

  function validateAndSetFiles(fileList) {
    const incoming = Array.from(fileList || []);
    if (incoming.length === 0) return;

    const rejectedExcluded = [];
    const rejectedUnsupported = [];
    const rejectedOversize = [];
    const accepted = [];
    let runningTotal = 0;

    for (const file of incoming) {
      const ext = getExtension(file.name);
      if (EXCLUDED_EXTENSIONS.includes(ext)) {
        rejectedExcluded.push(file.name);
        continue;
      }
      if (!ALLOWED_EXTENSIONS.includes(ext)) {
        rejectedUnsupported.push(file.name);
        continue;
      }
      if (file.size > MAX_FILE_BYTES) {
        rejectedOversize.push(file.name);
        continue;
      }
      runningTotal += file.size;
      accepted.push(file);
    }

    if (rejectedExcluded.length > 0) {
      setValidationError({
        code: 'FORMAT_EXCLUDED',
        detail: `CSV (.csv) and legacy Excel (.xls) files are not supported: ${rejectedExcluded.join(', ')}. Use .xlsx workbooks or supported images (.jpg, .jpeg, .png, .webp).`
      });
      setSelectedFiles([]);
      return;
    }

    if (rejectedUnsupported.length > 0) {
      setValidationError({
        code: 'UNSUPPORTED_FILE',
        detail: `Unsupported file(s): ${rejectedUnsupported.join(', ')}. Accepted formats: .xlsx, .jpg, .jpeg, .png, .webp.`
      });
      setSelectedFiles([]);
      return;
    }

    if (rejectedOversize.length > 0) {
      setValidationError({
        code: 'FILE_TOO_LARGE',
        detail: `File(s) exceed the 15 MB per-file limit: ${rejectedOversize.join(', ')}.`
      });
      setSelectedFiles([]);
      return;
    }

    if (runningTotal > MAX_BATCH_BYTES) {
      setValidationError({
        code: 'BATCH_TOO_LARGE',
        detail: 'Total selected file size exceeds the 50 MB batch limit.'
      });
      setSelectedFiles([]);
      return;
    }

    setValidationError(null);
    setSelectedFiles(accepted);
  }

  function handleDrop(e) {
    e.preventDefault();
    setIsDragging(false);
    if (isUploading || disabledExternal) return;
    validateAndSetFiles(e.dataTransfer?.files);
  }

  function handleClearFiles() {
    setSelectedFiles([]);
    setValidationError(null);
    if (xlsxInputRef.current) xlsxInputRef.current.value = '';
    if (folderInputRef.current) folderInputRef.current.value = '';
  }

  async function handleSubmit(e) {
    e.preventDefault();
    if (isUploading || disabledExternal) return;

    const parsedUrls = urlsText
      .split(/\r?\n/)
      .map((line) => line.trim())
      .filter(Boolean);

    if (selectedFiles.length === 0 && parsedUrls.length === 0) {
      setValidationError({
        code: 'EMPTY_INGRESS',
        detail: 'Select at least one .xlsx/image file or enter a Google Sheets, Google Drive, or image URL.'
      });
      return;
    }

    setIsUploading(true);
    setActiveStepIndex(0);
    setValidationError(null);
    if (onStagingStart) {
      onStagingStart();
    }

    try {
      const stagedResult = await stageImportBatch({
        files: selectedFiles,
        sourceUrls: parsedUrls
      });

      setSelectedFiles([]);
      setUrlsText('');
      if (xlsxInputRef.current) xlsxInputRef.current.value = '';
      if (folderInputRef.current) folderInputRef.current.value = '';

      if (onStageCompleted) {
        onStageCompleted(stagedResult);
      }
    } catch (err) {
      setValidationError({
        code: err.code || 'STAGING_FAILED',
        detail: err.detail || err.message || 'Multi-source upload & staging failed.',
        traceId: err.traceId
      });
      if (onStagingFailed) {
        onStagingFailed();
      }
    } finally {
      setIsUploading(false);
    }
  }

  const totalSelectedBytes = selectedFiles.reduce((acc, f) => acc + f.size, 0);
  const controlsDisabled = isUploading || disabledExternal;

  return (
    <section className="panel" aria-labelledby="unified-ingress-heading" aria-busy={isUploading}>
      <h2 id="unified-ingress-heading" className="panel-title">
        Multi-Source Data &amp; Image Ingress
      </h2>
      <p className="panel-description">
        Upload <code>.xlsx</code> workbooks, local image folders, Google Sheets links, Google Drive links, or direct URLs.
        (<code>.csv</code> and <code>.xls</code> are rejected.)
      </p>

      <div className="ingress-mode-tabs" role="group" aria-label="File selection mode">
        <button
          id="mode-xlsx-btn"
          type="button"
          className={`btn-preset ${selectionMode === 'xlsx' ? 'btn-preset-active' : ''}`}
          onClick={() => setSelectionMode('xlsx')}
          disabled={controlsDisabled}
        >
          Select .xlsx File
        </button>
        <button
          id="mode-folder-btn"
          type="button"
          className={`btn-preset ${selectionMode === 'folder' ? 'btn-preset-active' : ''}`}
          onClick={() => setSelectionMode('folder')}
          disabled={controlsDisabled}
        >
          Select Folder / Multiple Files
        </button>
      </div>

      <form id="unified-ingress-form" className="form-grid" onSubmit={handleSubmit}>
        <div
          className={`ingress-dropzone ${isDragging ? 'ingress-dropzone-active' : ''}`}
          onDragOver={(e) => {
            e.preventDefault();
            if (!controlsDisabled) setIsDragging(true);
          }}
          onDragLeave={() => setIsDragging(false)}
          onDrop={handleDrop}
        >
          {selectionMode === 'xlsx' ? (
            <div className="field-group">
              <label className="field-label" htmlFor="ingress-xlsx-input">
                Local .xlsx Workbook (max 15 MB)
              </label>
              <input
                ref={xlsxInputRef}
                id="ingress-xlsx-input"
                type="file"
                accept=".xlsx,application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
                className="csv-file-input"
                onChange={(e) => validateAndSetFiles(e.target.files)}
                disabled={controlsDisabled}
              />
            </div>
          ) : (
            <div className="field-group">
              <label className="field-label" htmlFor="ingress-folder-input">
                Local Folder or Multiple Files (.xlsx, .jpg, .jpeg, .png, .webp)
              </label>
              <input
                ref={folderInputRef}
                id="ingress-folder-input"
                type="file"
                webkitdirectory=""
                directory=""
                multiple
                accept=".xlsx,.jpg,.jpeg,.png,.webp"
                className="csv-file-input"
                onChange={(e) => validateAndSetFiles(e.target.files)}
                disabled={controlsDisabled}
              />
            </div>
          )}

          <p className="dropzone-hint">
            Or drag &amp; drop <code>.xlsx</code> and image files here
          </p>

          {selectedFiles.length > 0 && (
            <div id="selected-ingress-files" className="selected-file-pill">
              <span className="selected-file-name">
                {selectedFiles.length} file{selectedFiles.length === 1 ? '' : 's'} ready
              </span>
              <span className="selected-file-size">
                {formatFileSize(totalSelectedBytes)}{' '}
                <button
                  type="button"
                  className="btn-link-clear"
                  onClick={handleClearFiles}
                  disabled={controlsDisabled}
                >
                  Clear
                </button>
              </span>
            </div>
          )}
        </div>

        <div className="field-group">
          <label className="field-label" htmlFor="ingress-urls-input">
            Google Sheets, Google Drive, or Image URL(s) <span className="field-optional">(one per line)</span>
          </label>
          <textarea
            id="ingress-urls-input"
            rows={3}
            className="field-input field-input-mono"
            placeholder={
              'https://docs.google.com/spreadsheets/d/...\nhttps://drive.google.com/drive/folders/...\nhttps://supplier.example.com/car.jpg'
            }
            value={urlsText}
            onChange={(e) => setUrlsText(e.target.value)}
            disabled={controlsDisabled}
          />
        </div>

        <button
          id="submit-ingress-btn"
          type="submit"
          className="btn-primary"
          disabled={controlsDisabled || (selectedFiles.length === 0 && !urlsText.trim())}
        >
          {isUploading && <span className="btn-spinner" aria-hidden="true" />}
          {isUploading ? UPLOAD_STEPS[activeStepIndex] : 'Upload / Process'}
        </button>
      </form>

      {isUploading && (
        <div id="ingress-progress-steps" className="upload-progress-card" role="status" aria-live="polite">
          {UPLOAD_STEPS.map((label, idx) => {
            const stateClass =
              idx < activeStepIndex
                ? 'upload-step-done'
                : idx === activeStepIndex
                  ? 'upload-step-active'
                  : 'upload-step-pending';
            return (
              <div key={label} className={`upload-step-row ${stateClass}`}>
                <span className="upload-step-dot" aria-hidden="true" />
                <span>{label}</span>
              </div>
            );
          })}
        </div>
      )}

      {validationError && (
        <div
          id="ingress-error-banner"
          className="feedback-banner feedback-banner-error"
          role="alert"
          aria-live="polite"
        >
          <div className="feedback-code-header">
            <span className="error-code-pill">{validationError.code}</span>
            <span>Staging Failed</span>
          </div>
          <p className="feedback-detail">{validationError.detail}</p>
          {validationError.traceId && <div className="feedback-meta">Trace ID: {validationError.traceId}</div>}
        </div>
      )}
    </section>
  );
}
