import React, { useEffect, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import StatusBadge from './StatusBadge';
import ImagePlaceholder from './ImagePlaceholder';
import ImageReplaceForm from './ImageReplaceForm';
import ImageAddForm from './ImageAddForm';
import { deleteVehicle, deleteVehicleImage, getVehicle, resolveInternalImageUrl } from '../services/vehicleApi';

function formatBytes(bytes) {
  if (!bytes || bytes <= 0) return null;
  if (bytes < 1024) return `${bytes} B`;
  const kb = bytes / 1024;
  if (kb < 1024) return `${kb.toFixed(1)} KB`;
  return `${(kb / 1024).toFixed(2)} MB`;
}

function normalizeImages(vehicle) {
  if (Array.isArray(vehicle.images)) {
    return vehicle.images;
  }

  if (vehicle.imageId && vehicle.imageUrl) {
    return [
      {
        id: vehicle.imageId,
        imageUrl: vehicle.imageUrl,
        status: vehicle.imageStatus,
        contentType: vehicle.contentType,
        originalFileName: null,
        fileSize: vehicle.fileSize,
        width: vehicle.width,
        height: vehicle.height,
        totalPixels: (vehicle.width || 0) * (vehicle.height || 0),
        format: vehicle.format,
        retrievalStrategy: vehicle.retrievalStrategy,
        createdAt: vehicle.createdAt,
        updatedAt: vehicle.updatedAt
      }
    ];
  }

  return [];
}

export default function VehicleCard({ vehicle, onUpdated }) {
  const navigate = useNavigate();
  const images = normalizeImages(vehicle);
  const [selectedIndex, setSelectedIndex] = useState(0);
  const [imageLoadFailed, setImageLoadFailed] = useState(false);
  const [showReplaceForm, setShowReplaceForm] = useState(false);
  const [showAddForm, setShowAddForm] = useState(false);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [confirmDeleteVehicle, setConfirmDeleteVehicle] = useState(false);
  const [deletingVehicle, setDeletingVehicle] = useState(false);
  const [showDetails, setShowDetails] = useState(false);
  const [details, setDetails] = useState(null);
  const [detailsLoading, setDetailsLoading] = useState(false);
  const [detailsError, setDetailsError] = useState(null);
  const [actionBanner, setActionBanner] = useState(null);

  function handleCardClick(e) {
    if (
      e.target.closest(
        'button, a, input, textarea, select, form, label, .replace-drawer, .details-panel'
      )
    ) {
      return;
    }
    navigate(`/vehicles/${vehicle.id}`);
  }

  useEffect(() => {
    if (images.length === 0) {
      setSelectedIndex(0);
    } else if (selectedIndex >= images.length) {
      setSelectedIndex(images.length - 1);
    }
  }, [images.length, selectedIndex]);

  const safeIndex = images.length > 0 ? Math.min(selectedIndex, images.length - 1) : 0;
  const currentImage = images[safeIndex] || null;
  const internalImageSrc = currentImage ? resolveInternalImageUrl(currentImage.imageUrl) : null;
  const downloadHref = internalImageSrc ? `${internalImageSrc}/download` : null;

  function handleSelectIndex(nextIndex) {
    if (images.length === 0) return;
    const wrapped = (nextIndex + images.length) % images.length;
    setSelectedIndex(wrapped);
    setImageLoadFailed(false);
    setConfirmDelete(false);
  }

  function handleReplaced() {
    setShowReplaceForm(false);
    setImageLoadFailed(false);
    setDetails(null);
    setActionBanner({ type: 'success', text: 'Stored image replaced successfully.' });
    if (onUpdated) {
      onUpdated();
    }
  }

  function handleAdded(result) {
    setShowAddForm(false);
    setImageLoadFailed(false);
    setDetails(null);
    const addedCount = result?.successfulCount ?? result?.addedImages?.length ?? 1;
    const failedCount = result?.failedCount ?? 0;
    const skippedCount = result?.skippedCount ?? 0;
    let summary = `Added ${addedCount} image${addedCount === 1 ? '' : 's'} to vehicle.`;
    if (failedCount > 0 || skippedCount > 0) {
      summary += ` (${failedCount} failed, ${skippedCount} skipped due to limit.)`;
    }
    setActionBanner({ type: 'success', text: summary });
    if (onUpdated) {
      onUpdated();
    }
  }

  async function handleConfirmDelete() {
    if (!currentImage || deleting) return;
    setDeleting(true);
    setActionBanner(null);

    try {
      await deleteVehicleImage(vehicle.id, currentImage.id);
      setConfirmDelete(false);
      setShowReplaceForm(false);
      setImageLoadFailed(false);
      setDetails(null);
      setActionBanner({ type: 'success', text: 'Selected image deleted successfully.' });
      if (onUpdated) {
        onUpdated();
      }
    } catch (err) {
      setActionBanner({
        type: 'error',
        text: err.detail || err.message || 'Unable to delete the selected image.'
      });
    } finally {
      setDeleting(false);
    }
  }

  async function handleConfirmDeleteVehicle() {
    if (deletingVehicle) return;
    setDeletingVehicle(true);
    setActionBanner(null);

    try {
      await deleteVehicle(vehicle.id);
      if (onUpdated) {
        onUpdated();
      }
    } catch (err) {
      setActionBanner({
        type: 'error',
        text: err.detail || err.message || 'Unable to delete the vehicle.'
      });
      setDeletingVehicle(false);
    }
  }

  async function handleDetailsToggle() {
    if (showDetails) {
      setShowDetails(false);
      return;
    }

    setShowDetails(true);
    if (details) {
      return;
    }

    setDetailsLoading(true);
    setDetailsError(null);
    try {
      setDetails(await getVehicle(vehicle.id));
    } catch (error) {
      setDetailsError(error.detail || error.message || 'Unable to load vehicle details.');
    } finally {
      setDetailsLoading(false);
    }
  }

  const activeDetailsImage =
    details?.images && currentImage
      ? details.images.find((img) => img.id === currentImage.id) || details.images[safeIndex] || currentImage
      : currentImage;

  return (
    <article
      className="vehicle-card vehicle-card-clickable"
      id={`vehicle-card-${vehicle.id}`}
      onClick={handleCardClick}
    >
      <div className="vehicle-media-frame">
        {internalImageSrc && !imageLoadFailed ? (
          <img
            src={internalImageSrc}
            alt={`${vehicle.year} ${vehicle.make} ${vehicle.model} (${safeIndex + 1} of ${images.length})`}
            loading="lazy"
            decoding="async"
            className="vehicle-image"
            onError={() => setImageLoadFailed(true)}
          />
        ) : (
          <ImagePlaceholder
            reason={images.length === 0 ? 'No images stored for this vehicle' : 'Stored image unavailable'}
          />
        )}

        {images.length > 0 && (
          <span className="carousel-counter" aria-label={`Image ${safeIndex + 1} of ${images.length}`}>
            {safeIndex + 1} / {images.length}
          </span>
        )}

        {images.length > 1 && (
          <>
            <button
              type="button"
              className="carousel-nav carousel-nav-prev"
              aria-label="Previous image"
              onClick={() => handleSelectIndex(safeIndex - 1)}
            >
              &#8249;
            </button>
            <button
              type="button"
              className="carousel-nav carousel-nav-next"
              aria-label="Next image"
              onClick={() => handleSelectIndex(safeIndex + 1)}
            >
              &#8250;
            </button>
          </>
        )}
      </div>

      <div className="vehicle-card-body">
        {actionBanner && (
          <div
            className={`feedback-banner ${
              actionBanner.type === 'error' ? 'feedback-banner-error' : 'feedback-banner-success'
            }`}
            role="status"
          >
            {actionBanner.text}
          </div>
        )}
        <div className="vehicle-card-top">
          <div>
            <h3 className="vehicle-title">
              {vehicle.year} {vehicle.make} {vehicle.model}
            </h3>
            {vehicle.variant && <p className="vehicle-variant">{vehicle.variant}</p>}
          </div>
          <StatusBadge status={currentImage ? currentImage.status : vehicle.imageStatus} />
        </div>

        <div className="metadata-specs">
          {currentImage?.format && <span className="spec-tag">{currentImage.format}</span>}
          {currentImage?.contentType && <span className="spec-tag">{currentImage.contentType}</span>}
          {currentImage?.width && currentImage?.height && (
            <span className="spec-tag">
              {currentImage.width}&times;{currentImage.height}px
            </span>
          )}
          {currentImage?.fileSize && <span className="spec-tag">{formatBytes(currentImage.fileSize)}</span>}
          {currentImage?.retrievalStrategy && (
            <span className="spec-tag">Strategy: {currentImage.retrievalStrategy}</span>
          )}
        </div>

        {currentImage?.imageUrl && (
          <div className="internal-route-box" title={`Served internally from ${currentImage.imageUrl}`}>
            Internal API: {currentImage.imageUrl}
          </div>
        )}

        <div className="vehicle-card-actions">
          {downloadHref ? (
            <a
              id={`download-image-${vehicle.id}`}
              href={downloadHref}
              className="btn-secondary"
              download
            >
              Download Stored Copy
            </a>
          ) : (
            <span />
          )}

          <button
            id={`details-${vehicle.id}`}
            type="button"
            className="btn-secondary"
            onClick={handleDetailsToggle}
            aria-expanded={showDetails}
          >
            {showDetails ? 'Hide Details' : 'View Details'}
          </button>

          <button
            id={`toggle-add-${vehicle.id}`}
            type="button"
            className="btn-secondary"
            onClick={() => {
              setShowAddForm((prev) => !prev);
              setShowReplaceForm(false);
              setConfirmDelete(false);
            }}
          >
            {showAddForm ? 'Close Add' : 'Add Images'}
          </button>

          {currentImage && (
            <>
              <button
                id={`toggle-replace-${vehicle.id}`}
                type="button"
                className="btn-secondary"
                onClick={() => {
                  setShowReplaceForm((prev) => !prev);
                  setShowAddForm(false);
                  setConfirmDelete(false);
                }}
              >
                {showReplaceForm ? 'Close Replace' : 'Replace Image'}
              </button>

              <button
                id={`delete-image-${vehicle.id}`}
                type="button"
                className="btn-secondary btn-danger-outline"
                onClick={() => {
                  setConfirmDelete((prev) => !prev);
                  setConfirmDeleteVehicle(false);
                  setShowReplaceForm(false);
                  setShowAddForm(false);
                }}
                disabled={deleting || deletingVehicle}
              >
                Delete Image
              </button>
            </>
          )}

          <button
            id={`delete-vehicle-${vehicle.id}`}
            type="button"
            className="btn-secondary btn-danger-outline"
            onClick={() => {
              setConfirmDeleteVehicle((prev) => !prev);
              setConfirmDelete(false);
              setShowReplaceForm(false);
              setShowAddForm(false);
            }}
            disabled={deleting || deletingVehicle}
          >
            Delete Vehicle
          </button>
        </div>

        {confirmDeleteVehicle && (
          <div className="replace-drawer delete-confirm-drawer" role="alert">
            <p className="feedback-detail">
              Delete this entire vehicle ({vehicle.year} {vehicle.make} {vehicle.model}) and all {images.length} stored image{images.length === 1 ? '' : 's'}?
            </p>
            <div className="replace-actions">
              <button
                id={`confirm-delete-vehicle-${vehicle.id}`}
                type="button"
                className="btn-danger"
                onClick={handleConfirmDeleteVehicle}
                disabled={deletingVehicle}
              >
                {deletingVehicle ? 'Deleting Vehicle...' : 'Confirm Delete Vehicle'}
              </button>
              <button
                id={`cancel-delete-vehicle-${vehicle.id}`}
                type="button"
                className="btn-secondary"
                onClick={() => setConfirmDeleteVehicle(false)}
                disabled={deletingVehicle}
              >
                Cancel
              </button>
            </div>
          </div>
        )}

        {confirmDelete && currentImage && (
          <div className="replace-drawer delete-confirm-drawer" role="alert">
            <p className="feedback-detail">
              Delete this image ({currentImage.width}&times;{currentImage.height}px, {currentImage.contentType})? The vehicle and any other stored images will remain untouched.
            </p>
            <div className="replace-actions">
              <button
                id={`confirm-delete-${vehicle.id}`}
                type="button"
                className="btn-danger"
                onClick={handleConfirmDelete}
                disabled={deleting}
              >
                {deleting ? 'Deleting...' : 'Confirm Delete'}
              </button>
              <button
                id={`cancel-delete-${vehicle.id}`}
                type="button"
                className="btn-secondary"
                onClick={() => setConfirmDelete(false)}
                disabled={deleting}
              >
                Cancel
              </button>
            </div>
          </div>
        )}

        {showDetails && (
          <div className="details-panel" aria-live="polite">
            <h4>Vehicle &amp; Selected Image Details</h4>
            {detailsLoading && <p className="details-muted">Loading details...</p>}
            {detailsError && (
              <p className="details-error" role="alert">
                {detailsError}
              </p>
            )}
            {(details || vehicle) && (
              <dl className="details-list">
                <div>
                  <dt>Vehicle ID</dt>
                  <dd>{(details || vehicle).id}</dd>
                </div>
                <div>
                  <dt>Total images</dt>
                  <dd>{images.length}</dd>
                </div>
                <div>
                  <dt>Image ID</dt>
                  <dd>{activeDetailsImage?.id || 'Unavailable'}</dd>
                </div>
                <div>
                  <dt>Content type</dt>
                  <dd>{activeDetailsImage?.contentType || 'Unavailable'}</dd>
                </div>
                <div>
                  <dt>Dimensions</dt>
                  <dd>
                    {activeDetailsImage?.width && activeDetailsImage?.height
                      ? `${activeDetailsImage.width} × ${activeDetailsImage.height}px`
                      : 'Unavailable'}
                  </dd>
                </div>
                {activeDetailsImage?.originalFileName && (
                  <div>
                    <dt>Filename</dt>
                    <dd>{activeDetailsImage.originalFileName}</dd>
                  </div>
                )}
                <div>
                  <dt>Retrieved by</dt>
                  <dd>{activeDetailsImage?.retrievalStrategy || 'Unavailable'}</dd>
                </div>
                <div>
                  <dt>Updated</dt>
                  <dd>{new Date((details || vehicle).updatedAt).toLocaleString()}</dd>
                </div>
              </dl>
            )}
          </div>
        )}

        {showAddForm && (
          <ImageAddForm
            vehicleId={vehicle.id}
            onAdded={handleAdded}
            onCancel={() => setShowAddForm(false)}
          />
        )}

        {showReplaceForm && currentImage && (
          <ImageReplaceForm
            vehicleId={vehicle.id}
            imageId={currentImage.id}
            onReplaced={handleReplaced}
            onCancel={() => setShowReplaceForm(false)}
          />
        )}
      </div>
    </article>
  );
}
