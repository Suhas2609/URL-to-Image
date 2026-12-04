import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { useNavigate, useParams } from 'react-router-dom';
import ImagePlaceholder from '../components/ImagePlaceholder';
import ImageReplaceForm from '../components/ImageReplaceForm';
import StatusBadge from '../components/StatusBadge';
import { getVehicle, resolveInternalImageUrl } from '../services/vehicleApi';

function parseMetadata(vehicle) {
  if (!vehicle) return {};
  if (vehicle.metadata && typeof vehicle.metadata === 'object' && !Array.isArray(vehicle.metadata)) {
    return vehicle.metadata;
  }
  if (typeof vehicle.metadataJson === 'string' && vehicle.metadataJson.trim()) {
    try {
      const parsed = JSON.parse(vehicle.metadataJson);
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        return parsed;
      }
    } catch {
      // Ignore malformed JSON
    }
  }
  return {};
}

function normalizeVehicleImages(vehicle) {
  if (!vehicle) return [];
  if (Array.isArray(vehicle.images) && vehicle.images.length > 0) {
    return [...vehicle.images].sort((a, b) => (a.displayOrder ?? 0) - (b.displayOrder ?? 0));
  }
  if (vehicle.imageId && vehicle.imageUrl) {
    return [
      {
        id: vehicle.imageId,
        imageUrl: vehicle.imageUrl,
        status: vehicle.imageStatus,
        contentType: vehicle.contentType,
        fileSize: vehicle.fileSize,
        width: vehicle.width,
        height: vehicle.height,
        format: vehicle.format,
        retrievalStrategy: vehicle.retrievalStrategy,
        displayOrder: 1,
        isPrimary: true
      }
    ];
  }
  return [];
}

function formatPrice(val) {
  if (val === null || val === undefined || val === '') return null;
  const num = Number(val);
  if (!Number.isFinite(num)) return String(val);
  return new Intl.NumberFormat('en-IN', { style: 'currency', currency: 'INR', maximumFractionDigits: 0 }).format(num);
}

function formatKm(val) {
  if (val === null || val === undefined || val === '') return null;
  const num = Number(val);
  if (!Number.isFinite(num)) return String(val);
  return `${num.toLocaleString('en-IN')} km`;
}

export default function VehicleDetailsPage() {
  const { id } = useParams();
  const navigate = useNavigate();

  const [vehicle, setVehicle] = useState(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(null);
  const [activeImageIndex, setActiveImageIndex] = useState(0);
  const [brokenImageIds, setBrokenImageIds] = useState(() => new Set());
  const [showReplacePrimary, setShowReplacePrimary] = useState(false);
  const [copiedLink, setCopiedLink] = useState(false);

  const loadVehicle = useCallback(async () => {
    setLoading(true);
    setError(null);
    try {
      const data = await getVehicle(id);
      setVehicle(data);
      setActiveImageIndex(0);
      setBrokenImageIds(new Set());
    } catch (err) {
      setError(err.detail || err.message || 'Unable to load vehicle details.');
    } finally {
      setLoading(false);
    }
  }, [id]);

  useEffect(() => {
    loadVehicle();
  }, [loadVehicle]);

  const images = useMemo(() => normalizeVehicleImages(vehicle), [vehicle]);
  const metadata = useMemo(() => parseMetadata(vehicle), [vehicle]);
  const safeIndex = images.length > 0 ? Math.min(activeImageIndex, images.length - 1) : 0;
  const activeImage = images[safeIndex] || null;
  const activeSrc = activeImage ? resolveInternalImageUrl(activeImage.imageUrl) : null;
  const primaryImage = images[0] || null;

  const locationValue =
    metadata.Location || metadata.location || metadata.City || metadata.city || null;
  const metadataEntries = Object.entries(metadata);

  async function handleShareListing() {
    const shareUrl = window.location.href;
    try {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(shareUrl);
      }
      setCopiedLink(true);
      setTimeout(() => setCopiedLink(false), 2500);
    } catch {
      setCopiedLink(true);
      setTimeout(() => setCopiedLink(false), 2500);
    }
  }

  return (
    <main className="details-page-container">
      <div className="details-top-nav">
        <button
          id="back-to-inventory-btn"
          type="button"
          className="btn-secondary"
          onClick={() => navigate('/')}
        >
          &larr; Back to Inventory
        </button>
      </div>

      {loading && (
        <div className="empty-catalog" role="status">
          <h3>Loading vehicle dossier...</h3>
          <p>Fetching stored imagery and verified specifications.</p>
        </div>
      )}

      {!loading && error && (
        <div className="feedback-banner feedback-banner-error" role="alert">
          <div className="feedback-code-header">
            <span className="error-code-pill">LOAD_FAILED</span>
          </div>
          <p className="feedback-detail">{error}</p>
        </div>
      )}

      {!loading && vehicle && (
        <>
          <section className="details-hero-grid" aria-label="Vehicle Overview">
            {/* Left Column: Interactive Media Gallery */}
            <div className="details-gallery-column">
              <div className="details-main-viewport">
                {activeSrc && !brokenImageIds.has(activeImage.id) ? (
                  <img
                    src={activeSrc}
                    alt={`${vehicle.make} ${vehicle.model} view ${safeIndex + 1}`}
                    className="details-main-image"
                    onError={() =>
                      setBrokenImageIds((prev) => new Set([...prev, activeImage.id]))
                    }
                  />
                ) : (
                  <ImagePlaceholder
                    reason={
                      images.length === 0
                        ? 'No images stored for this vehicle'
                        : 'Stored image unavailable'
                    }
                  />
                )}
                {images.length > 0 && (
                  <span className="carousel-counter">
                    {safeIndex + 1} / {images.length}
                  </span>
                )}
              </div>

              {images.length > 0 && (
                <div className="details-thumb-strip" role="list" aria-label="Vehicle photo thumbnails">
                  {images.map((img, idx) => {
                    const thumbSrc = resolveInternalImageUrl(img.imageUrl);
                    const isActive = idx === safeIndex;
                    return (
                      <button
                        key={img.id || idx}
                        type="button"
                        className={`details-thumb-btn ${isActive ? 'details-thumb-btn-active' : ''}`}
                        onClick={() => setActiveImageIndex(idx)}
                        aria-label={`Select image ${idx + 1}`}
                        aria-current={isActive ? 'true' : 'false'}
                      >
                        {thumbSrc && !brokenImageIds.has(img.id) ? (
                          <img
                            src={thumbSrc}
                            alt={`Thumbnail ${idx + 1}`}
                            className="details-thumb-img"
                            onError={() =>
                              setBrokenImageIds((prev) => new Set([...prev, img.id]))
                            }
                          />
                        ) : (
                          <span className="details-thumb-fallback">#{idx + 1}</span>
                        )}
                      </button>
                    );
                  })}
                </div>
              )}
            </div>

            {/* Right Column: Vehicle Header, Quick-Spec Pills & Description Card */}
            <div className="details-info-column">
              <div className="details-title-block">
                <div className="details-status-row">
                  <StatusBadge status={activeImage ? activeImage.status : vehicle.imageStatus} />
                  {vehicle.vinOrStockNumber && (
                    <span className="spec-tag">Stock: {vehicle.vinOrStockNumber}</span>
                  )}
                </div>
                <h2 className="details-headline">
                  {[vehicle.make, vehicle.model, vehicle.variant].filter(Boolean).join(' ')},{' '}
                  {vehicle.year}
                </h2>
                <p className="details-subtitle">
                  {[vehicle.variant, locationValue].filter(Boolean).join(' · ') ||
                    'Verified Stored Vehicle Record'}
                </p>
              </div>

              <div className="details-pills-row" aria-label="Quick specifications">
                <span className="spec-pill">Year: {vehicle.year}</span>
                {vehicle.kmRan !== null && vehicle.kmRan !== undefined && (
                  <span className="spec-pill">{formatKm(vehicle.kmRan)}</span>
                )}
                {vehicle.fuelType && <span className="spec-pill">{vehicle.fuelType}</span>}
                {vehicle.transmission && <span className="spec-pill">{vehicle.transmission}</span>}
                {vehicle.askingPrice !== null && vehicle.askingPrice !== undefined && (
                  <span className="spec-pill spec-pill-accent">{formatPrice(vehicle.askingPrice)}</span>
                )}
                {metadataEntries.slice(0, 3).map(([k, v]) => (
                  <span key={k} className="spec-pill">
                    {k}: {v}
                  </span>
                ))}
              </div>

              <div className="details-description-card">
                <h3>Vehicle Overview</h3>
                <p>
                  {vehicle.description && vehicle.description.trim()
                    ? vehicle.description
                    : 'No editorial overview has been attached to this vehicle record yet.'}
                </p>
              </div>

              <div className="details-hero-actions">
                <button
                  id="share-listing-btn"
                  type="button"
                  className="btn-secondary"
                  onClick={handleShareListing}
                >
                  {copiedLink ? 'Listing Link Copied!' : 'Share Listing'}
                </button>

                {primaryImage && (
                  <button
                    id="toggle-replace-primary-btn"
                    type="button"
                    className="btn-primary"
                    onClick={() => setShowReplacePrimary((prev) => !prev)}
                  >
                    {showReplacePrimary ? 'Close Replace Image' : 'Replace Primary Image'}
                  </button>
                )}
              </div>

              {showReplacePrimary && primaryImage && (
                <ImageReplaceForm
                  vehicleId={vehicle.id}
                  imageId={primaryImage.id}
                  onReplaced={() => {
                    setShowReplacePrimary(false);
                    loadVehicle();
                  }}
                  onCancel={() => setShowReplacePrimary(false)}
                />
              )}
            </div>
          </section>

          {/* Bottom Section: Full Specifications Grid */}
          <section className="details-specs-section" aria-labelledby="full-specs-heading">
            <h3 id="full-specs-heading">Full Specifications</h3>
            <dl className="full-specs-grid">
              <div className="spec-cell">
                <dt>Make</dt>
                <dd>{vehicle.make || '—'}</dd>
              </div>
              <div className="spec-cell">
                <dt>Model</dt>
                <dd>{vehicle.model || '—'}</dd>
              </div>
              <div className="spec-cell">
                <dt>Variant</dt>
                <dd>{vehicle.variant || '—'}</dd>
              </div>
              <div className="spec-cell">
                <dt>Year</dt>
                <dd>{vehicle.year || '—'}</dd>
              </div>
              <div className="spec-cell">
                <dt>Fuel Type</dt>
                <dd>{vehicle.fuelType || '—'}</dd>
              </div>
              <div className="spec-cell">
                <dt>Transmission</dt>
                <dd>{vehicle.transmission || '—'}</dd>
              </div>
              <div className="spec-cell">
                <dt>Mileage</dt>
                <dd>{formatKm(vehicle.kmRan) || '—'}</dd>
              </div>
              <div className="spec-cell">
                <dt>VIN / Stock #</dt>
                <dd>{vehicle.vinOrStockNumber || '—'}</dd>
              </div>
              <div className="spec-cell">
                <dt>Asking Price</dt>
                <dd>{formatPrice(vehicle.askingPrice) || '—'}</dd>
              </div>
              {metadataEntries.map(([key, value]) => (
                <div key={key} className="spec-cell">
                  <dt>{key}</dt>
                  <dd>{value || '—'}</dd>
                </div>
              ))}
            </dl>
          </section>
        </>
      )}
    </main>
  );
}
