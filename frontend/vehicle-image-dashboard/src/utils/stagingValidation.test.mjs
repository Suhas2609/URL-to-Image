import test from 'node:test';
import assert from 'node:assert/strict';
import {
  evaluateStagedVehicle,
  normalizeStagedImageOrder,
  normalizeStagedVehicle
} from './stagingValidation.js';

test('evaluateStagedVehicle flips NeedsAttention -> Ready once Make, Model, Variant, Year, and >=1 Image are valid', () => {
  const missingVariant = normalizeStagedVehicle({
    candidateId: 'cand-0001',
    make: 'Porsche',
    model: '911',
    variant: '',
    year: 2024,
    stagedImages: [{ stagingKey: 'staging/1/01.jpg', previewUrl: 'https://s3/01.jpg' }]
  });

  assert.equal(missingVariant.validationStatus, 'NeedsAttention');
  assert.equal(missingVariant.selectedForCommit, false);
  assert.deepEqual(missingVariant.missingFields, ['Variant']);

  const fixed = normalizeStagedVehicle({
    ...missingVariant,
    variant: 'Carrera S'
  });

  assert.equal(fixed.validationStatus, 'Ready');
  assert.equal(fixed.selectedForCommit, true);
  assert.deepEqual(fixed.missingFields, []);
});

test('evaluateStagedVehicle rejects out-of-range Year and 0 stagedImages', () => {
  const invalid = evaluateStagedVehicle({
    make: 'BMW',
    model: 'M3',
    variant: 'Competition',
    year: '1850',
    stagedImages: []
  });

  assert.equal(invalid.validationStatus, 'NeedsAttention');
  assert.deepEqual(invalid.missingFields, ['Year', 'Images']);
});

test('normalizeStagedImageOrder updates displayOrder 1..N and sets isPrimary on index 0', () => {
  const reordered = normalizeStagedImageOrder([
    { stagingKey: 'k2', previewUrl: 'u2', displayOrder: 2, isPrimary: false },
    { stagingKey: 'k1', previewUrl: 'u1', displayOrder: 1, isPrimary: true }
  ]);

  assert.equal(reordered[0].stagingKey, 'k2');
  assert.equal(reordered[0].displayOrder, 1);
  assert.equal(reordered[0].isPrimary, true);

  assert.equal(reordered[1].stagingKey, 'k1');
  assert.equal(reordered[1].displayOrder, 2);
  assert.equal(reordered[1].isPrimary, false);
});
