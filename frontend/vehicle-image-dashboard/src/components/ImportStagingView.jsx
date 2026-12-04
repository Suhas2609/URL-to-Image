import React, { useState } from 'react';
import { commitStagedBatch, discardStagedBatch } from '../services/vehicleApi';
import StagedVehicleCard from './StagedVehicleCard';

export default function ImportStagingView({ stagedBatch, onUpdateVehicles, onDiscarded, onCommitted }) {
  const [discarding, setDiscarding] = useState(false);
  const [committing, setCommitting] = useState(false);
  const [actionFeedback, setActionFeedback] = useState(null);

  const vehicles = stagedBatch.vehicles || [];
  const totalVehicles = vehicles.length;
  const readyVehicles = vehicles.filter((v) => v.validationStatus === 'Ready');
  const needsAttentionCount = totalVehicles - readyVehicles.length;
  const selectedForCommit = readyVehicles.filter((v) => v.selectedForCommit);

  function handleVehicleChange(index, updatedVehicle) {
    const nextVehicles = vehicles.map((v, i) => (i === index ? updatedVehicle : v));
    onUpdateVehicles(nextVehicles);
  }

  async function handleDiscard() {
    if (discarding || committing) return;
    setDiscarding(true);
    setActionFeedback(null);

    try {
      await discardStagedBatch(stagedBatch.batchId);
      onDiscarded();
    } catch (err) {
      setActionFeedback({
        type: 'error',
        text: err.detail || err.message || 'Unable to discard staging batch from S3.'
      });
      setDiscarding(false);
    }
  }

  async function handleCommitReady() {
    if (committing || discarding || selectedForCommit.length === 0) return;
    setCommitting(true);
    setActionFeedback(null);

    try {
      const normalizedPayload = selectedForCommit.map((v) => ({
        candidateId: v.candidateId,
        make: v.make?.trim() || '',
        model: v.model?.trim() || '',
        variant: v.variant?.trim() || '',
        year: Number(v.year),
        vinOrStockNumber: v.vinOrStockNumber?.trim() || null,
        kmRan:
          v.kmRan === '' || v.kmRan === null || v.kmRan === undefined
            ? null
            : Math.trunc(Number(v.kmRan)),
        fuelType: v.fuelType?.trim() || null,
        transmission: v.transmission?.trim() || null,
        askingPrice:
          v.askingPrice === '' || v.askingPrice === null || v.askingPrice === undefined
            ? null
            : Number(v.askingPrice),
        description: v.description?.trim() || null,
        metadata: v.metadata || {},
        images: (v.stagedImages || []).map((img, idx) => ({
          stagingKey: img.stagingKey,
          displayOrder: idx + 1,
          isPrimary: idx === 0,
          contentType: img.contentType,
          sizeBytes: img.sizeBytes,
          width: img.width || 1,
          height: img.height || 1,
          sha256: img.sha256 || null
        }))
      }));

      const result = await commitStagedBatch({
        batchId: stagedBatch.batchId,
        vehicles: normalizedPayload
      });
      if (onCommitted) {
        onCommitted(result);
      }
    } catch (err) {
      if (err.status === 404 || err.status === 405) {
        setActionFeedback({
          type: 'warning',
          text: `Prepared ${selectedForCommit.length} Ready vehicle(s) for commit (Batch ${stagedBatch.batchId}). Backend POST /api/vehicles/import/commit will be enabled in Phase 5.`
        });
      } else {
        setActionFeedback({
          type: 'error',
          text: err.detail || err.message || 'Failed to commit staged vehicles.'
        });
      }
    } finally {
      setCommitting(false);
    }
  }

  return (
    <section id="import-staging-view" className="catalog-section" aria-labelledby="staging-view-heading">
      <div className="staging-summary-bar">
        <div className="staging-summary-info">
          <h2 id="staging-view-heading">Human-in-the-Loop Staging Review</h2>
          <div className="staging-counts-row">
            <span className="spec-tag">
              Batch: <code>{stagedBatch.batchId}</code>
            </span>
            <span className="spec-tag">
              Total Grouped: <strong>{totalVehicles}</strong>
            </span>
            <span className="status-badge status-badge-success">
              Ready: {readyVehicles.length}
            </span>
            <span className="status-badge status-badge-warning">
              NeedsAttention: {needsAttentionCount}
            </span>
          </div>
        </div>

        <div className="staging-summary-actions">
          <button
            id="discard-batch-btn"
            type="button"
            className="btn-secondary btn-danger-outline"
            onClick={handleDiscard}
            disabled={discarding || committing}
          >
            {discarding ? 'Discarding...' : 'Discard Batch'}
          </button>

          <button
            id="commit-ready-btn"
            type="button"
            className="btn-primary"
            onClick={handleCommitReady}
            disabled={readyVehicles.length === 0 || selectedForCommit.length === 0 || committing || discarding}
          >
            {committing
              ? 'Committing...'
              : `Commit Ready Vehicles (${selectedForCommit.length})`}
          </button>
        </div>
      </div>

      {stagedBatch.sourceWarnings && stagedBatch.sourceWarnings.length > 0 && (
        <div className="feedback-banner feedback-banner-warning" role="status">
          <strong>Source Warnings ({stagedBatch.sourceWarnings.length})</strong>
          <ul className="partial-failures-list">
            {stagedBatch.sourceWarnings.map((w, idx) => (
              <li key={idx}>{w}</li>
            ))}
          </ul>
        </div>
      )}

      {actionFeedback && (
        <div
          className={`feedback-banner ${
            actionFeedback.type === 'error' ? 'feedback-banner-error' : 'feedback-banner-warning'
          }`}
          role="alert"
        >
          {actionFeedback.text}
        </div>
      )}

      {vehicles.length === 0 ? (
        <div className="empty-catalog">
          <h3>No grouped vehicles in this staging batch</h3>
          <p>
            Discard this batch or upload an Excel (.xlsx) workbook with vehicle rows to inspect and stage records.
          </p>
        </div>
      ) : (
        <div className="staged-cards-list">
          {vehicles.map((vehicle, index) => (
            <StagedVehicleCard
              key={vehicle.candidateId}
              vehicle={vehicle}
              onChange={(updated) => handleVehicleChange(index, updated)}
            />
          ))}
        </div>
      )}
    </section>
  );
}
