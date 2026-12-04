export function evaluateStagedVehicle(vehicle) {
  const maxYear = new Date().getFullYear() + 1;

  const hasMake = Boolean(vehicle.make && String(vehicle.make).trim().length > 0);
  const hasModel = Boolean(vehicle.model && String(vehicle.model).trim().length > 0);
  const hasVariant = Boolean(vehicle.variant && String(vehicle.variant).trim().length > 0);

  const yearStr =
    vehicle.year === null || vehicle.year === undefined ? '' : String(vehicle.year).trim();
  const parsedYear = /^\d+$/.test(yearStr) ? Number(yearStr) : NaN;
  const hasValidYear =
    Number.isInteger(parsedYear) && parsedYear >= 1900 && parsedYear <= maxYear;

  const hasImages = Array.isArray(vehicle.stagedImages) && vehicle.stagedImages.length >= 1;

  const missingFields = [];
  if (!hasMake) missingFields.push('Make');
  if (!hasModel) missingFields.push('Model');
  if (!hasVariant) missingFields.push('Variant');
  if (!hasValidYear) missingFields.push('Year');
  if (!hasImages) missingFields.push('Images');

  const validationStatus = missingFields.length === 0 ? 'Ready' : 'NeedsAttention';

  return {
    missingFields,
    validationStatus,
    fieldErrors: {
      make: !hasMake,
      model: !hasModel,
      variant: !hasVariant,
      year: !hasValidYear,
      images: !hasImages
    }
  };
}

export function normalizeStagedImageOrder(images) {
  return (images || []).map((img, index) => ({
    ...img,
    displayOrder: index + 1,
    isPrimary: index === 0
  }));
}

export function normalizeStagedVehicle(rawVehicle) {
  const normalizedImages = normalizeStagedImageOrder(rawVehicle.stagedImages || []);
  const next = {
    ...rawVehicle,
    year: rawVehicle.year === null || rawVehicle.year === undefined ? '' : rawVehicle.year,
    kmRan: rawVehicle.kmRan === null || rawVehicle.kmRan === undefined ? '' : rawVehicle.kmRan,
    askingPrice:
      rawVehicle.askingPrice === null || rawVehicle.askingPrice === undefined
        ? ''
        : rawVehicle.askingPrice,
    stagedImages: normalizedImages,
    failedImages: Array.isArray(rawVehicle.failedImages) ? rawVehicle.failedImages : [],
    metadata: rawVehicle.metadata || {}
  };

  const evaluation = evaluateStagedVehicle(next);
  return {
    ...next,
    missingFields: evaluation.missingFields,
    validationStatus: evaluation.validationStatus,
    selectedForCommit: evaluation.validationStatus === 'Ready'
  };
}
