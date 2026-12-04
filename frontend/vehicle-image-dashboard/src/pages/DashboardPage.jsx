import React, { useCallback, useEffect, useState } from 'react';
import VehicleForm from '../components/VehicleForm';
import UnifiedIngressPanel, { UPLOAD_STEPS } from '../components/UnifiedIngressPanel';
import ImportStagingView from '../components/ImportStagingView';
import VehicleCard from '../components/VehicleCard';
import { exportVehiclesXlsx, listVehicles } from '../services/vehicleApi';
import { normalizeStagedVehicle } from '../utils/stagingValidation';

const PAGE_SIZE = 12;

export default function DashboardPage() {
  const [vehicles, setVehicles] = useState([]);
  const [page, setPage] = useState(1);
  const [totalCount, setTotalCount] = useState(0);
  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState(null);
  const [exporting, setExporting] = useState(false);
  const [catalogNotice, setCatalogNotice] = useState(null);

  // Phase 4 staging state: 'idle' | 'uploading' | 'staging'
  const [workflowState, setWorkflowState] = useState('idle');
  const [stagedBatch, setStagedBatch] = useState(null);
  const [overlayStep, setOverlayStep] = useState(0);

  const fetchCatalog = useCallback(async (targetPage = page) => {
    setLoading(true);
    setLoadError(null);
    try {
      const data = await listVehicles(targetPage, PAGE_SIZE);
      setVehicles(data.items || []);
      setPage(data.page || targetPage);
      setTotalCount(data.totalCount || 0);
    } catch (err) {
      setLoadError(err.detail || err.message || 'Unable to load stored vehicle records.');
    } finally {
      setLoading(false);
    }
  }, [page]);

  useEffect(() => {
    fetchCatalog(page);
  }, [page, fetchCatalog]);

  useEffect(() => {
    if (workflowState !== 'uploading') {
      setOverlayStep(0);
      return;
    }

    const t1 = setTimeout(() => setOverlayStep(1), 1200);
    const t2 = setTimeout(() => setOverlayStep(2), 2800);
    return () => {
      clearTimeout(t1);
      clearTimeout(t2);
    };
  }, [workflowState]);

  const totalPages = Math.max(1, Math.ceil(totalCount / PAGE_SIZE));

  function handleCatalogRefreshFromPageOne() {
    if (page !== 1) {
      setPage(1);
    } else {
      fetchCatalog(1);
    }
  }

  function handleStageCompleted(response) {
    const normalizedVehicles = (response?.vehicles || []).map(normalizeStagedVehicle);
    setStagedBatch({
      ...response,
      vehicles: normalizedVehicles
    });
    setCatalogNotice(null);
    setWorkflowState('staging');
  }

  async function handleExportXlsx() {
    if (exporting) return;
    setExporting(true);
    setCatalogNotice(null);
    try {
      const { blob, fileName } = await exportVehiclesXlsx();
      const objectUrl = URL.createObjectURL(blob);
      const anchor = document.createElement('a');
      anchor.href = objectUrl;
      anchor.download = fileName;
      document.body.appendChild(anchor);
      anchor.click();
      anchor.remove();
      URL.revokeObjectURL(objectUrl);
    } catch (err) {
      setCatalogNotice({
        type: 'error',
        text: err.detail || err.message || 'Failed to export vehicles workbook.'
      });
    } finally {
      setExporting(false);
    }
  }

  return (
    <main className="dashboard-container">
      <aside className="sidebar-static-section" aria-label="Vehicle Ingestion Controls">
        <div className="sidebar-window-header">
          <div className="window-dots" aria-hidden="true" title="Static Ingestion Pane">
            <span className="window-dot window-dot-red" />
            <span className="window-dot window-dot-yellow" />
            <span className="window-dot window-dot-green" />
          </div>
          <span className="sidebar-window-title">Ingestion Controls</span>
          <div className="sidebar-window-actions" aria-hidden="true" title="Static Section Indicator">
            <span className="action-dot" />
            <span className="action-dot" />
            <span className="action-dot" />
          </div>
        </div>
        <div className="sidebar-scrollable-content">
          <div className="sidebar-stack">
            <VehicleForm onVehicleCreated={handleCatalogRefreshFromPageOne} />
            <UnifiedIngressPanel
              disabledExternal={workflowState === 'staging'}
              onStagingStart={() => setWorkflowState('uploading')}
              onStageCompleted={handleStageCompleted}
              onStagingFailed={() => setWorkflowState('idle')}
            />
          </div>
        </div>
      </aside>

      {workflowState === 'staging' && stagedBatch ? (
        <ImportStagingView
          stagedBatch={stagedBatch}
          onUpdateVehicles={(nextVehicles) =>
            setStagedBatch((prev) => (prev ? { ...prev, vehicles: nextVehicles } : null))
          }
          onDiscarded={() => {
            setStagedBatch(null);
            setWorkflowState('idle');
          }}
          onCommitted={(commitResult) => {
            setStagedBatch(null);
            setWorkflowState('idle');
            if (commitResult) {
              setCatalogNotice({
                type: 'success',
                text: `Committed ${commitResult.committedCount} vehicle(s) to catalog (${commitResult.skippedCount} skipped).`
              });
            }
            handleCatalogRefreshFromPageOne();
          }}
        />
      ) : (
        <section className="catalog-section catalog-section-relative" aria-labelledby="catalog-heading" aria-busy={loading || workflowState === 'uploading'}>
          {workflowState === 'uploading' && (
            <div id="staging-loading-overlay" className="staging-loading-overlay" role="status" aria-live="polite">
              <div className="staging-overlay-card">
                <div className="overlay-spinner" aria-hidden="true" />
                <h3>Preparing Vehicle Staging Batch</h3>
                <p>Running multi-source extraction, AI schema mapping, and image verification.</p>
                <div className="overlay-steps-list">
                  {UPLOAD_STEPS.map((label, idx) => (
                    <div
                      key={label}
                      className={`upload-step-row ${
                        idx < overlayStep
                          ? 'upload-step-done'
                          : idx === overlayStep
                            ? 'upload-step-active'
                            : 'upload-step-pending'
                      }`}
                    >
                      <span className="upload-step-dot" aria-hidden="true" />
                      <span>{label}</span>
                    </div>
                  ))}
                </div>
                <div className="skeleton-bars" aria-hidden="true">
                  <div className="skeleton-bar skeleton-bar-lg" />
                  <div className="skeleton-bar skeleton-bar-md" />
                </div>
              </div>
            </div>
          )}

          <div className="catalog-header">
            <div className="catalog-title-group">
              <h2 id="catalog-heading">Internally Stored Vehicle Catalog</h2>
              <p>
                All images below are served strictly from <code>/api/images/&#123;id&#125;</code> with native lazy loading and zero supplier hotlinking.
              </p>
            </div>

            <div className="replace-actions">
              <button
                id="export-xlsx-btn"
                type="button"
                className="btn-secondary"
                onClick={handleExportXlsx}
                disabled={exporting || loading}
              >
                {exporting ? 'Exporting...' : 'Export .xlsx'}
              </button>

              <button
                id="refresh-catalog-btn"
                type="button"
                className="btn-secondary"
                onClick={() => fetchCatalog(page)}
                disabled={loading}
              >
                {loading ? 'Refreshing...' : `Refresh (${totalCount})`}
              </button>
            </div>
          </div>

          {catalogNotice && (
            <div
              className={`feedback-banner ${
                catalogNotice.type === 'error' ? 'feedback-banner-error' : 'feedback-banner-success'
              }`}
              role="status"
            >
              {catalogNotice.text}
            </div>
          )}

          {loadError && (
            <div className="feedback-banner feedback-banner-error" role="alert">
              <div className="feedback-code-header">
                <span className="error-code-pill">CATALOG_LOAD_ERROR</span>
              </div>
              <p className="feedback-detail">{loadError}</p>
            </div>
          )}

          {loading && vehicles.length === 0 && !loadError ? (
            <div className="empty-catalog" role="status">
              <h3>Loading stored vehicles...</h3>
              <p>Retrieving the latest records from the backend.</p>
            </div>
          ) : !loading && vehicles.length === 0 && !loadError ? (
            <div className="empty-catalog">
              <h3>No vehicles ingested yet</h3>
              <p>
                Submit a supplier vehicle and image URL on the left (or click one of the quick verification presets) to retrieve, validate, and store an image.
              </p>
            </div>
          ) : (
            <div className="vehicle-grid">
              {vehicles.map((vehicle) => (
                <VehicleCard
                  key={vehicle.id}
                  vehicle={vehicle}
                  onUpdated={() => fetchCatalog(page)}
                />
              ))}
            </div>
          )}

          {totalCount > PAGE_SIZE && (
            <nav className="pagination-bar" aria-label="Vehicle catalog pagination">
              <span>
                Page <strong>{page}</strong> of <strong>{totalPages}</strong> ({totalCount} total vehicles)
              </span>
              <div className="replace-actions">
                <button
                  id="prev-page-btn"
                  type="button"
                  className="btn-secondary"
                  disabled={page <= 1 || loading}
                  onClick={() => setPage((p) => Math.max(1, p - 1))}
                >
                  Previous
                </button>
                <button
                  id="next-page-btn"
                  type="button"
                  className="btn-secondary"
                  disabled={page >= totalPages || loading}
                  onClick={() => setPage((p) => Math.min(totalPages, p + 1))}
                >
                  Next
                </button>
              </div>
            </nav>
          )}
        </section>
      )}
    </main>
  );
}
