import React, { useState } from 'react';
import { addVehicleImages } from '../services/vehicleApi';

export default function ImageAddForm({ vehicleId, onAdded, onCancel }) {
  const [urlsText, setUrlsText] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState(null);

  async function handleSubmit(e) {
    e.preventDefault();

    const parsedUrls = urlsText
      .split(/\r?\n/)
      .map((line) => line.trim())
      .filter(Boolean);

    if (parsedUrls.length === 0) return;

    setSubmitting(true);
    setError(null);

    try {
      const result = await addVehicleImages(vehicleId, parsedUrls);
      setUrlsText('');
      onAdded(result);
    } catch (err) {
      setError({
        code: err.code || 'ADD_IMAGES_FAILED',
        detail: err.detail || err.message || 'Unable to add images. Existing images were preserved.'
      });
    } finally {
      setSubmitting(false);
    }
  }

  return (
    <form className="replace-drawer" onSubmit={handleSubmit}>
      <label className="field-label" htmlFor={`add-urls-${vehicleId}`}>
        Add Image URL(s) or Google Drive Folder (one per line, max 10)
      </label>
      <textarea
        id={`add-urls-${vehicleId}`}
        rows={3}
        required
        className="field-input field-input-mono"
        placeholder={'https://supplier.example.com/photo1.jpg\nhttps://drive.google.com/drive/folders/...'}
        value={urlsText}
        onChange={(e) => setUrlsText(e.target.value)}
        disabled={submitting}
      />
      <div className="replace-actions">
        <button
          id={`submit-add-${vehicleId}`}
          type="submit"
          className="btn-primary"
          disabled={submitting}
        >
          {submitting ? 'Ingesting & Validating...' : 'Add Image(s)'}
        </button>
        <button
          id={`cancel-add-${vehicleId}`}
          type="button"
          className="btn-secondary"
          onClick={onCancel}
          disabled={submitting}
        >
          Cancel
        </button>
      </div>

      {error && (
        <div className="feedback-banner feedback-banner-error" role="alert">
          <div className="feedback-code-header">
            <span className="error-code-pill">{error.code}</span>
            <span>Existing images preserved</span>
          </div>
          <p className="feedback-detail">{error.detail}</p>
        </div>
      )}
    </form>
  );
}
