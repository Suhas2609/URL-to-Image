import React, { useEffect, useRef, useState } from 'react';
import { regenerateVehicleDescription } from '../services/vehicleApi';
import { evaluateStagedVehicle, normalizeStagedImageOrder } from '../utils/stagingValidation';

function parseOptionalInt(value) {
  if (value === null || value === undefined || String(value).trim() === '') return null;
  const n = Number(String(value).replace(/,/g, '').trim());
  return Number.isFinite(n) ? Math.trunc(n) : null;
}

function parseOptionalDecimal(value) {
  if (value === null || value === undefined || String(value).trim() === '') return null;
  const n = Number(String(value).replace(/,/g, '').trim());
  return Number.isFinite(n) ? n : null;
}

export default function StagedVehicleCard({ vehicle, onChange }) {
  const descriptionRef = useRef(null);
  const [draggedIndex, setDraggedIndex] = useState(null);
  const [showExtraSpecs, setShowExtraSpecs] = useState(false);
  const [regenerating, setRegenerating] = useState(false);
  const [regenError, setRegenError] = useState(null);
  const [brokenPreviewKeys, setBrokenPreviewKeys] = useState(() => new Set());

  const evaluation = evaluateStagedVehicle(vehicle);
  const isReady = evaluation.validationStatus === 'Ready';
  const extraEntries = Object.entries(vehicle.metadata || {});
  const images = vehicle.stagedImages || [];

  // Auto-resize description textarea cleanly whenever prose changes
  useEffect(() => {
    const el = descriptionRef.current;
    if (!el) return;
    el.style.height = 'auto';
    el.style.height = `${Math.max(82, el.scrollHeight)}px`;
  }, [vehicle.description]);

  function commitVehicleUpdate(patch) {
    const updated = { ...vehicle, ...patch };
    const nextEval = evaluateStagedVehicle(updated);
    const wasReady = vehicle.validationStatus === 'Ready';
    const nextReady = nextEval.validationStatus === 'Ready';

    let nextSelected = updated.selectedForCommit;
    if (!nextReady) {
      nextSelected = false;
    } else if (!wasReady && nextReady) {
      nextSelected = true;
    }

    onChange({
      ...updated,
      missingFields: nextEval.missingFields,
      validationStatus: nextEval.validationStatus,
      selectedForCommit: nextSelected
    });
  }

  function handleReorderImages(nextImages) {
    commitVehicleUpdate({
      stagedImages: normalizeStagedImageOrder(nextImages)
    });
  }

  function handleMoveImage(fromIdx, toIdx) {
    if (toIdx < 0 || toIdx >= images.length || fromIdx === toIdx) return;
    const copy = [...images];
    const [moved] = copy.splice(fromIdx, 1);
    copy.splice(toIdx, 0, moved);
    handleReorderImages(copy);
  }

  function handleSetPrimary(idx) {
    if (idx <= 0 || idx >= images.length) return;
    const copy = [...images];
    const [chosen] = copy.splice(idx, 1);
    copy.unshift(chosen);
    handleReorderImages(copy);
  }

  function handleRemoveImage(idx) {
    if (images.length <= 1) return;
    const copy = images.filter((_, i) => i !== idx);
    handleReorderImages(copy);
  }

  function handleDismissFailures() {
    commitVehicleUpdate({ failedImages: [] });
  }

  async function handleRegenerateDescription() {
    if (regenerating) return;
    setRegenerating(true);
    setRegenError(null);

    try {
      const result = await regenerateVehicleDescription({
        candidateId: vehicle.candidateId,
        make: vehicle.make || null,
        model: vehicle.model || null,
        variant: vehicle.variant || null,
        year: parseOptionalInt(vehicle.year),
        vinOrStockNumber: vehicle.vinOrStockNumber || null,
        kmRan: parseOptionalInt(vehicle.kmRan),
        fuelType: vehicle.fuelType || null,
        transmission: vehicle.transmission || null,
        askingPrice: parseOptionalDecimal(vehicle.askingPrice),
        existingDescription: vehicle.description || null,
        metadata: vehicle.metadata || {}
      });

      if (result.error) {
        setRegenError(result.error);
      } else {
        commitVehicleUpdate({
          description: result.description ?? vehicle.description ?? '',
          descriptionGenerated: Boolean(result.wasGenerated),
          descriptionError: null
        });
      }
    } catch (err) {
      setRegenError(err.detail || err.message || 'Unable to regenerate description.');
    } finally {
      setRegenerating(false);
    }
  }

  return (
    <article
      id={`staged-card-${vehicle.candidateId}`}
      className={`staged-card ${isReady ? 'staged-card-ready' : 'staged-card-attention'}`}
    >
      <header className="staged-card-header">
        <label className="staged-select-label">
          <input
            id={`select-commit-${vehicle.candidateId}`}
            type="checkbox"
            checked={Boolean(isReady && vehicle.selectedForCommit)}
            disabled={!isReady}
            onChange={(e) =>
              onChange({
                ...vehicle,
                selectedForCommit: isReady ? e.target.checked : false
              })
            }
          />
          <span className="staged-card-title">
            {vehicle.make || 'Unknown Make'} {vehicle.model || 'Unknown Model'}{' '}
            {vehicle.variant ? `· ${vehicle.variant}` : ''}
          </span>
        </label>

        <div className="staged-status-group">
          <span className={`status-badge ${isReady ? 'status-badge-success' : 'status-badge-warning'}`}>
            {isReady ? 'Ready' : 'NeedsAttention'}
          </span>
          {evaluation.missingFields.length > 0 && (
            <span className="missing-fields-note">
              Missing: {evaluation.missingFields.join(', ')}
            </span>
          )}
        </div>
      </header>

      <div className="staged-fields-grid">
        <div className="field-group">
          <label className="field-label" htmlFor={`make-${vehicle.candidateId}`}>
            Make {evaluation.fieldErrors.make && <span className="required-pill">Required</span>}
          </label>
          <input
            id={`make-${vehicle.candidateId}`}
            type="text"
            className={`field-input ${evaluation.fieldErrors.make ? 'field-input-invalid' : ''}`}
            value={vehicle.make || ''}
            onChange={(e) => commitVehicleUpdate({ make: e.target.value })}
            placeholder="e.g. Porsche"
          />
        </div>

        <div className="field-group">
          <label className="field-label" htmlFor={`model-${vehicle.candidateId}`}>
            Model {evaluation.fieldErrors.model && <span className="required-pill">Required</span>}
          </label>
          <input
            id={`model-${vehicle.candidateId}`}
            type="text"
            className={`field-input ${evaluation.fieldErrors.model ? 'field-input-invalid' : ''}`}
            value={vehicle.model || ''}
            onChange={(e) => commitVehicleUpdate({ model: e.target.value })}
            placeholder="e.g. 911"
          />
        </div>

        <div className="field-group">
          <label className="field-label" htmlFor={`variant-${vehicle.candidateId}`}>
            Variant {evaluation.fieldErrors.variant && <span className="required-pill">Required</span>}
          </label>
          <input
            id={`variant-${vehicle.candidateId}`}
            type="text"
            className={`field-input ${evaluation.fieldErrors.variant ? 'field-input-invalid' : ''}`}
            value={vehicle.variant || ''}
            onChange={(e) => commitVehicleUpdate({ variant: e.target.value })}
            placeholder="e.g. Carrera S"
          />
        </div>

        <div className="field-group">
          <label className="field-label" htmlFor={`year-${vehicle.candidateId}`}>
            Year {evaluation.fieldErrors.year && <span className="required-pill">Required</span>}
          </label>
          <input
            id={`year-${vehicle.candidateId}`}
            type="number"
            min={1900}
            max={new Date().getFullYear() + 1}
            className={`field-input ${evaluation.fieldErrors.year ? 'field-input-invalid' : ''}`}
            value={vehicle.year ?? ''}
            onChange={(e) => commitVehicleUpdate({ year: e.target.value })}
            placeholder="e.g. 2024"
          />
        </div>

        <div className="field-group">
          <label className="field-label" htmlFor={`vin-${vehicle.candidateId}`}>
            VIN / Stock #
          </label>
          <input
            id={`vin-${vehicle.candidateId}`}
            type="text"
            className="field-input field-input-mono"
            value={vehicle.vinOrStockNumber || ''}
            onChange={(e) => commitVehicleUpdate({ vinOrStockNumber: e.target.value })}
          />
        </div>

        <div className="field-group">
          <label className="field-label" htmlFor={`km-${vehicle.candidateId}`}>
            Km Ran
          </label>
          <input
            id={`km-${vehicle.candidateId}`}
            type="number"
            min={0}
            className="field-input"
            value={vehicle.kmRan ?? ''}
            onChange={(e) => commitVehicleUpdate({ kmRan: e.target.value })}
          />
        </div>

        <div className="field-group">
          <label className="field-label" htmlFor={`fuel-${vehicle.candidateId}`}>
            Fuel Type
          </label>
          <input
            id={`fuel-${vehicle.candidateId}`}
            type="text"
            className="field-input"
            value={vehicle.fuelType || ''}
            onChange={(e) => commitVehicleUpdate({ fuelType: e.target.value })}
          />
        </div>

        <div className="field-group">
          <label className="field-label" htmlFor={`trans-${vehicle.candidateId}`}>
            Transmission
          </label>
          <input
            id={`trans-${vehicle.candidateId}`}
            type="text"
            className="field-input"
            value={vehicle.transmission || ''}
            onChange={(e) => commitVehicleUpdate({ transmission: e.target.value })}
          />
        </div>

        <div className="field-group">
          <label className="field-label" htmlFor={`price-${vehicle.candidateId}`}>
            Asking Price
          </label>
          <input
            id={`price-${vehicle.candidateId}`}
            type="number"
            min={0}
            step="0.01"
            className="field-input"
            value={vehicle.askingPrice ?? ''}
            onChange={(e) => commitVehicleUpdate({ askingPrice: e.target.value })}
          />
        </div>
      </div>

      {extraEntries.length > 0 && (
        <div className="extra-specs-block">
          <button
            type="button"
            className="btn-preset"
            onClick={() => setShowExtraSpecs((prev) => !prev)}
            aria-expanded={showExtraSpecs}
          >
            {showExtraSpecs ? 'Hide' : 'Show'} Extra Specs ({extraEntries.length})
          </button>
          {showExtraSpecs && (
            <div className="metadata-specs" style={{ marginTop: '0.5rem' }}>
              {extraEntries.map(([k, v]) => (
                <span key={k} className="spec-tag">
                  <strong>{k}:</strong> {v}
                </span>
              ))}
            </div>
          )}
        </div>
      )}

      <div className="staged-description-block">
        <div className="staged-section-row">
          <label className="field-label" htmlFor={`desc-${vehicle.candidateId}`}>
            Vehicle Description {vehicle.descriptionGenerated && <span className="ai-tag">AI Enriched</span>}
          </label>
          <button
            id={`regen-desc-${vehicle.candidateId}`}
            type="button"
            className="btn-secondary"
            onClick={handleRegenerateDescription}
            disabled={regenerating}
          >
            {regenerating && <span className="btn-spinner btn-spinner-dark" aria-hidden="true" />}
            {regenerating ? 'Regenerating...' : 'Regenerate Description'}
          </button>
        </div>

        <textarea
          ref={descriptionRef}
          id={`desc-${vehicle.candidateId}`}
          className="field-input staged-description-textarea"
          value={vehicle.description || ''}
          onChange={(e) => commitVehicleUpdate({ description: e.target.value })}
          placeholder="Concise vehicle overview grounded in inventory specs..."
        />

        {(regenError || vehicle.descriptionError) && (
          <div className="feedback-banner feedback-banner-error" role="alert">
            {regenError || vehicle.descriptionError}
          </div>
        )}
      </div>

      <div className="staged-gallery-block">
        <div className="staged-section-row">
          <span className="field-label">
            Staged Images ({images.length})
            {evaluation.fieldErrors.images && (
              <>
                {' '}
                <span className="required-pill">At least 1 required</span>
              </>
            )}
          </span>
          <span className="gallery-hint">Drag &amp; drop thumbnails or use arrows to reorder</span>
        </div>

        {images.length === 0 ? (
          <div className="feedback-banner feedback-banner-warning">
            No valid images staged for this vehicle yet. Fix broken links or discard this vehicle.
          </div>
        ) : (
          <div className="staged-thumbnails-strip">
            {images.map((img, idx) => {
              const isBroken = brokenPreviewKeys.has(img.stagingKey);
              return (
                <div
                  key={img.stagingKey}
                  draggable
                  onDragStart={() => setDraggedIndex(idx)}
                  onDragOver={(e) => e.preventDefault()}
                  onDrop={() => {
                    if (draggedIndex !== null && draggedIndex !== idx) {
                      handleMoveImage(draggedIndex, idx);
                    }
                    setDraggedIndex(null);
                  }}
                  onDragEnd={() => setDraggedIndex(null)}
                  className={`staged-thumb-card ${img.isPrimary ? 'staged-thumb-primary' : ''} ${
                    draggedIndex === idx ? 'staged-thumb-dragging' : ''
                  }`}
                >
                  <div className="staged-thumb-media">
                    {!isBroken ? (
                      <img
                        src={img.previewUrl}
                        alt={`${vehicle.make || 'Vehicle'} preview ${idx + 1}`}
                        className="staged-thumb-img"
                        onError={() =>
                          setBrokenPreviewKeys((prev) => new Set([...prev, img.stagingKey]))
                        }
                      />
                    ) : (
                      <div className="staged-thumb-fallback">Preview Ready</div>
                    )}
                    <span className="staged-order-badge">
                      #{img.displayOrder}
                      {img.isPrimary ? ' · Primary' : ''}
                    </span>
                  </div>

                  <div className="staged-thumb-actions">
                    <button
                      type="button"
                      className="thumb-icon-btn"
                      title="Move Left"
                      aria-label={`Move image ${idx + 1} left`}
                      disabled={idx === 0}
                      onClick={() => handleMoveImage(idx, idx - 1)}
                    >
                      &larr;
                    </button>
                    <button
                      type="button"
                      className="thumb-icon-btn"
                      title="Move Right"
                      aria-label={`Move image ${idx + 1} right`}
                      disabled={idx === images.length - 1}
                      onClick={() => handleMoveImage(idx, idx + 1)}
                    >
                      &rarr;
                    </button>
                    {!img.isPrimary && (
                      <button
                        type="button"
                        className="thumb-primary-btn"
                        onClick={() => handleSetPrimary(idx)}
                      >
                        Set Primary
                      </button>
                    )}
                    <button
                      type="button"
                      className="thumb-remove-btn"
                      title={
                        images.length <= 1
                          ? 'At least 1 image is required'
                          : 'Remove staged image'
                      }
                      aria-label={`Remove image ${idx + 1}`}
                      disabled={images.length <= 1}
                      onClick={() => handleRemoveImage(idx)}
                    >
                      &times;
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </div>

      {vehicle.failedImages && vehicle.failedImages.length > 0 && (
        <div className="feedback-banner feedback-banner-warning staged-failures-strip" role="status">
          <div className="staged-section-row">
            <strong>Failed Images ({vehicle.failedImages.length})</strong>
            <button type="button" className="btn-link-clear" onClick={handleDismissFailures}>
              Dismiss
            </button>
          </div>
          <ul className="partial-failures-list">
            {vehicle.failedImages.map((f, idx) => (
              <li key={idx}>
                <code>{f.sourceUrl}</code>: {f.reason}
              </li>
            ))}
          </ul>
        </div>
      )}
    </article>
  );
}
