import React from 'react';
import { Link, Route, Routes } from 'react-router-dom';
import DashboardPage from './pages/DashboardPage';
import VehicleDetailsPage from './pages/VehicleDetailsPage';

export default function App() {
  return (
    <div className="app-shell">
      <header className="app-header">
        <div className="app-header-inner">
          <div className="brand-group">
            <h1 className="brand-title">
              <Link to="/" className="brand-link">
                VehicleImageSystem
              </Link>
            </h1>
            <p className="brand-subtitle">
              Multi-Source Vehicle Image Retrieval, Validation, Internal Storage &amp; Delivery
            </p>
          </div>
          <div className="security-summary-bar" aria-label="Active pipeline protections">
            <span className="security-chip">URL Policy Validation</span>
            <span className="security-chip">20 MB Stream Cap</span>
            <span className="security-chip">Magic-Byte &amp; Pixel Decode</span>
            <span className="security-chip">Immutable Internal Delivery</span>
          </div>
        </div>
      </header>
      <Routes>
        <Route path="/" element={<DashboardPage />} />
        <Route path="/vehicles/:id" element={<VehicleDetailsPage />} />
        <Route path="*" element={<DashboardPage />} />
      </Routes>
    </div>
  );
}
