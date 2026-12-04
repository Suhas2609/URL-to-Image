const API_BASE = import.meta.env.VITE_API_BASE_URL || '';

export class ApiError extends Error {
  constructor({ code, title, detail, status, traceId, retryable, retryAfterSeconds }) {
    super(detail || title || 'Request failed');
    this.name = 'ApiError';
    this.code = code || 'INTERNAL_ERROR';
    this.title = title || 'Request Failed';
    this.detail = detail || 'An unexpected error occurred.';
    this.status = status || 500;
    this.traceId = traceId || null;
    this.retryable = Boolean(retryable);
    this.retryAfterSeconds = retryAfterSeconds ?? null;
  }
}

async function parseResponse(response) {
  if (response.ok) {
    if (response.status === 204) {
      return null;
    }

    const text = await response.text();
    return text ? JSON.parse(text) : null;
  }

  let errorPayload = null;
  try {
    errorPayload = await response.json();
  } catch {
    // Fallback if non-JSON error response
  }

  if (errorPayload && typeof errorPayload === 'object') {
    const validationDetails = errorPayload.errors
      ? Object.values(errorPayload.errors).flat().join(' ')
      : null;

    throw new ApiError({
      code: errorPayload.code || 'HTTP_ERROR',
      title: errorPayload.title || 'Request Failed',
      detail:
        errorPayload.detail ||
        validationDetails ||
        errorPayload.title ||
        `Server responded with status ${response.status}.`,
      status: errorPayload.status || response.status,
      traceId: errorPayload.traceId || null,
      retryable: errorPayload.retryable || false,
      retryAfterSeconds: errorPayload.retryAfterSeconds ?? null
    });
  }

  throw new ApiError({
    code: 'NETWORK_OR_SERVER_ERROR',
    title: 'Request Failed',
    detail: `HTTP ${response.status}: ${response.statusText || 'Unable to process request.'}`,
    status: response.status
  });
}

async function request(url, options) {
  try {
    const response = await fetch(url, options);
    return parseResponse(response);
  } catch (error) {
    if (error instanceof ApiError) {
      throw error;
    }

    throw new ApiError({
      code: 'NETWORK_ERROR',
      title: 'Unable to reach the API',
      detail: 'The backend could not be reached. Check that the ASP.NET Core API is running and try again.',
      status: 0,
      retryable: true
    });
  }
}

export async function listVehicles(page = 1, pageSize = 12) {
  return request(
    `${API_BASE}/api/vehicles?page=${encodeURIComponent(page)}&pageSize=${encodeURIComponent(pageSize)}`,
    {
      headers: { Accept: 'application/json' }
    }
  );
}

export async function getVehicle(id) {
  return request(`${API_BASE}/api/vehicles/${encodeURIComponent(id)}`, {
    headers: { Accept: 'application/json' }
  });
}

export async function createVehicle(payload) {
  return request(`${API_BASE}/api/vehicles`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json'
    },
    body: JSON.stringify(payload)
  });
}

export async function addVehicleImages(vehicleId, imageUrls) {
  const payload = Array.isArray(imageUrls)
    ? { imageUrls }
    : { imageUrl: imageUrls };

  return request(`${API_BASE}/api/vehicles/${encodeURIComponent(vehicleId)}/images`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json'
    },
    body: JSON.stringify(payload)
  });
}

export async function replaceImage(vehicleId, imageId, imageUrl) {
  const endpoint = imageId
    ? `${API_BASE}/api/vehicles/${encodeURIComponent(vehicleId)}/images/${encodeURIComponent(imageId)}`
    : `${API_BASE}/api/vehicles/${encodeURIComponent(vehicleId)}/image`;

  return request(endpoint, {
    method: 'PUT',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json'
    },
    body: JSON.stringify({ imageUrl })
  });
}

export async function deleteVehicleImage(vehicleId, imageId) {
  return request(
    `${API_BASE}/api/vehicles/${encodeURIComponent(vehicleId)}/images/${encodeURIComponent(imageId)}`,
    {
      method: 'DELETE',
      headers: { Accept: 'application/json' }
    }
  );
}

export async function deleteVehicle(vehicleId) {
  return request(`${API_BASE}/api/vehicles/${encodeURIComponent(vehicleId)}`, {
    method: 'DELETE',
    headers: { Accept: 'application/json' }
  });
}

export async function importVehiclesCsv(file) {
  const formData = new FormData();
  formData.append('file', file);

  return request(`${API_BASE}/api/vehicles/import`, {
    method: 'POST',
    headers: {
      Accept: 'application/json'
    },
    body: formData
  });
}

export async function submitIngressBatch({ files = [], sourceUrls = [] }) {
  const formData = new FormData();
  for (const file of files) {
    formData.append('files', file);
  }
  for (const url of sourceUrls) {
    formData.append('sourceUrls', url);
  }

  return request(`${API_BASE}/api/vehicles/import/ingress`, {
    method: 'POST',
    headers: {
      Accept: 'application/json'
    },
    body: formData
  });
}

export async function submitCleanPreviewBatch({ files = [], sourceUrls = [] }) {
  const formData = new FormData();
  for (const file of files) {
    formData.append('files', file);
  }
  for (const url of sourceUrls) {
    formData.append('sourceUrls', url);
  }

  return request(`${API_BASE}/api/vehicles/import/clean`, {
    method: 'POST',
    headers: {
      Accept: 'application/json'
    },
    body: formData
  });
}

export async function stageImportBatch({ files = [], sourceUrls = [] }) {
  const formData = new FormData();
  for (const file of files) {
    formData.append('files', file);
  }
  for (const url of sourceUrls) {
    formData.append('sourceUrls', url);
  }

  return request(`${API_BASE}/api/vehicles/import/stage`, {
    method: 'POST',
    headers: {
      Accept: 'application/json'
    },
    body: formData
  });
}

export async function regenerateVehicleDescription(payload) {
  return request(`${API_BASE}/api/vehicles/import/regenerate-description`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json'
    },
    body: JSON.stringify(payload)
  });
}

export async function discardStagedBatch(batchId) {
  return request(`${API_BASE}/api/vehicles/import/staging/${encodeURIComponent(batchId)}`, {
    method: 'DELETE',
    headers: { Accept: 'application/json' }
  });
}

export async function commitStagedBatch({ batchId, vehicles }) {
  return request(`${API_BASE}/api/vehicles/import/commit`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json'
    },
    body: JSON.stringify({ batchId, vehicles })
  });
}

export async function exportVehiclesXlsx(params = {}) {
  const query = new URLSearchParams();
  if (params.search) query.set('search', params.search);
  if (params.make) query.set('make', params.make);
  if (params.fuelType) query.set('fuelType', params.fuelType);
  if (params.year) query.set('year', String(params.year));

  const qs = query.toString();
  const url = `${API_BASE}/api/vehicles/export${qs ? `?${qs}` : ''}`;
  const response = await fetch(url, {
    headers: {
      Accept: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'
    }
  });

  if (!response.ok) {
    throw new ApiError({
      code: 'EXPORT_FAILED',
      title: 'Export Failed',
      detail: `Failed to export .xlsx catalog (HTTP ${response.status}).`,
      status: response.status
    });
  }

  const blob = await response.blob();
  const disposition = response.headers.get('content-disposition') || '';
  const match = disposition.match(/filename="?([^"]+)"?/i);
  const fileName = match?.[1] || 'vehicles-export.xlsx';

  return { blob, fileName };
}

export function resolveInternalImageUrl(imageUrl) {
  if (!imageUrl) return null;
  if (/^https?:\/\//i.test(imageUrl)) return imageUrl;
  return `${API_BASE}${imageUrl}`;
}
