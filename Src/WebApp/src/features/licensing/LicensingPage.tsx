import { useState } from "react";
import Notice from "../../components/Notice";
import { api } from "../../interop/api";
import { errorMessage } from "../../interop/errorMessage";
import type { VerifyLicenseResult } from "../../types/domain";
import "./LicensingPage.css";

/**
 * Offline RSA-3072 Licensing Studio: generate keypairs, issue signed `.obfylic` tokens,
 * compute local hardware IDs, and verify tokens completely offline with zero SaaS dependency.
 */
export default function LicensingPage() {
  const [keySizeBits, setKeySizeBits] = useState(3072);
  const [privateKeyPem, setPrivateKeyPem] = useState("");
  const [publicKeyPem, setPublicKeyPem] = useState("");

  const [product, setProduct] = useState("MyApp");
  const [customer, setCustomer] = useState("Acme Corp");
  const [email, setEmail] = useState("");
  const [expiresUtc, setExpiresUtc] = useState("");
  const [maxMajor, setMaxMajor] = useState("");
  const [featuresText, setFeaturesText] = useState("pro");
  const [hardwareId, setHardwareId] = useState("");

  const [token, setToken] = useState("");
  const [requiredFeature, setRequiredFeature] = useState("");
  const [enforceHwid, setEnforceHwid] = useState(false);
  const [verifyResult, setVerifyResult] = useState<VerifyLicenseResult | null>(null);

  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [statusMessage, setStatusMessage] = useState<string | null>(null);

  async function handleGenerateKeys() {
    setBusy("keygen");
    setError(null);
    setStatusMessage(null);
    try {
      const res = await api.licensing.generateKeyPair(keySizeBits);
      setPrivateKeyPem(res.privateKeyPem);
      setPublicKeyPem(res.publicKeyPem);
      setStatusMessage(`Generated fresh RSA-${res.keySizeBits} keypair locally.`);
    } catch (err) {
      setError(errorMessage(err));
    } finally {
      setBusy(null);
    }
  }

  async function handleComputeHwid() {
    setBusy("hwid");
    setError(null);
    try {
      const res = await api.licensing.hardwareId(product || "Obfy");
      setHardwareId(res.hardwareId);
      setStatusMessage(`Computed machine HWID for salt "${product || "Obfy"}".`);
    } catch (err) {
      setError(errorMessage(err));
    } finally {
      setBusy(null);
    }
  }

  async function handleSign() {
    setBusy("sign");
    setError(null);
    setStatusMessage(null);
    setVerifyResult(null);
    try {
      const features = featuresText
        .split(",")
        .map((s) => s.trim())
        .filter((s) => s.length > 0);
      const parsedMajor = maxMajor.trim().length > 0 ? Number.parseInt(maxMajor.trim(), 10) : null;
      const res = await api.licensing.sign({
        privateKeyPem,
        product,
        customer,
        email: email || null,
        expiresUtc: expiresUtc || null,
        maxMajorVersion: Number.isFinite(parsedMajor) ? parsedMajor : null,
        features,
        hardwareId: hardwareId || null,
      });
      setToken(res.token);
      setStatusMessage("Signed offline .obfylic license token.");
    } catch (err) {
      setError(errorMessage(err));
    } finally {
      setBusy(null);
    }
  }

  async function handleVerify() {
    setBusy("verify");
    setError(null);
    setStatusMessage(null);
    try {
      const res = await api.licensing.verify({
        token,
        publicKeyPem,
        expectedProduct: product || null,
        requiredFeature: requiredFeature || null,
        enforceHardwareId: enforceHwid,
        hardwareSalt: product || null,
      });
      setVerifyResult(res);
    } catch (err) {
      setError(errorMessage(err));
    } finally {
      setBusy(null);
    }
  }

  return (
    <section className="page licensing-page" data-testid="licensing-page">
      <header className="page-head">
        <div>
          <h1>Licensing Studio</h1>
          <p className="page-sub">
            100% free, MIT-licensed, offline RSA-3072 software licensing. Keys never leave your machine.
          </p>
        </div>
      </header>

      {error && (
        <Notice tone="error" title="Licensing error">
          {error}
        </Notice>
      )}
      {statusMessage && (
        <Notice tone="info" title="Done">
          {statusMessage}
        </Notice>
      )}

      <div className="licensing-grid">
        <div className="lic-card">
          <div className="lic-card-head">
            <h2>1. RSA Keypair</h2>
            <div className="lic-inline">
              <label htmlFor="lic-key-bits">Key size</label>
              <select
                id="lic-key-bits"
                value={keySizeBits}
                onChange={(e) => setKeySizeBits(Number(e.target.value))}
                disabled={busy !== null}
              >
                <option value={2048}>RSA-2048</option>
                <option value={3072}>RSA-3072 (Recommended)</option>
                <option value={4096}>RSA-4096</option>
              </select>
              <button type="button" className="btn btn-primary" onClick={() => void handleGenerateKeys()} disabled={busy !== null}>
                {busy === "keygen" ? "Generating…" : "Generate Keypair"}
              </button>
            </div>
          </div>

          <div className="lic-field">
            <label htmlFor="lic-priv-key">Private Key PEM (keep offline — never ship)</label>
            <textarea
              id="lic-priv-key"
              rows={4}
              value={privateKeyPem}
              onChange={(e) => setPrivateKeyPem(e.target.value)}
              placeholder="-----BEGIN PRIVATE KEY-----"
            />
          </div>

          <div className="lic-field">
            <label htmlFor="lic-pub-key">Public Key PEM (embed via obfy.json licensing.publicKeyPem)</label>
            <textarea
              id="lic-pub-key"
              rows={4}
              value={publicKeyPem}
              onChange={(e) => setPublicKeyPem(e.target.value)}
              placeholder="-----BEGIN PUBLIC KEY-----"
            />
          </div>
        </div>

        <div className="lic-card">
          <div className="lic-card-head">
            <h2>2. Issue Signed License (.obfylic)</h2>
            <button type="button" className="btn btn-primary" onClick={() => void handleSign()} disabled={busy !== null}>
              {busy === "sign" ? "Signing…" : "Sign License"}
            </button>
          </div>

          <div className="lic-form-two">
            <div className="lic-field">
              <label htmlFor="lic-product">Product</label>
              <input id="lic-product" value={product} onChange={(e) => setProduct(e.target.value)} />
            </div>
            <div className="lic-field">
              <label htmlFor="lic-customer">Customer</label>
              <input id="lic-customer" value={customer} onChange={(e) => setCustomer(e.target.value)} />
            </div>
            <div className="lic-field">
              <label htmlFor="lic-email">Email (optional)</label>
              <input id="lic-email" value={email} onChange={(e) => setEmail(e.target.value)} placeholder="ops@customer.com" />
            </div>
            <div className="lic-field">
              <label htmlFor="lic-expires">Expires UTC (optional)</label>
              <input id="lic-expires" value={expiresUtc} onChange={(e) => setExpiresUtc(e.target.value)} placeholder="2027-12-31" />
            </div>
            <div className="lic-field">
              <label htmlFor="lic-features">Features (comma-separated)</label>
              <input id="lic-features" value={featuresText} onChange={(e) => setFeaturesText(e.target.value)} placeholder="pro, export" />
            </div>
            <div className="lic-field">
              <label htmlFor="lic-max-major">Max Major Version (optional)</label>
              <input id="lic-max-major" value={maxMajor} onChange={(e) => setMaxMajor(e.target.value)} placeholder="2" />
            </div>
          </div>

          <div className="lic-field">
            <label htmlFor="lic-hwid">Hardware ID Lock (optional)</label>
            <div className="lic-inline">
              <input id="lic-hwid" value={hardwareId} onChange={(e) => setHardwareId(e.target.value)} placeholder="hwid:..." />
              <button type="button" className="btn" onClick={() => void handleComputeHwid()} disabled={busy !== null}>
                {busy === "hwid" ? "Computing…" : "This Machine HWID"}
              </button>
            </div>
          </div>
        </div>

        <div className="lic-card lic-card-wide">
          <div className="lic-card-head">
            <h2>3. Token &amp; Offline Verification</h2>
            <div className="lic-inline">
              <input
                aria-label="Required feature"
                value={requiredFeature}
                onChange={(e) => setRequiredFeature(e.target.value)}
                placeholder="Required feature (optional)"
              />
              <label className="lic-checkbox">
                <input type="checkbox" checked={enforceHwid} onChange={(e) => setEnforceHwid(e.target.checked)} />
                Enforce HWID
              </label>
              <button type="button" className="btn btn-primary" onClick={() => void handleVerify()} disabled={busy !== null}>
                {busy === "verify" ? "Verifying…" : "Verify Token"}
              </button>
            </div>
          </div>

          <div className="lic-field">
            <label htmlFor="lic-token">Signed Token (save as license.obfylic)</label>
            <textarea
              id="lic-token"
              rows={3}
              value={token}
              onChange={(e) => setToken(e.target.value)}
              placeholder="OBFYLIC1.<payload>.<signature>"
            />
          </div>

          {verifyResult && (
            <div
              className={`lic-verify-box ${verifyResult.isValid ? "valid" : "invalid"}`}
              data-testid="verify-result"
            >
              <strong>{verifyResult.isValid ? "VALID LICENSE" : `INVALID (${verifyResult.failureReason})`}</strong>
              {verifyResult.failureMessage && <p>{verifyResult.failureMessage}</p>}
              {verifyResult.product && (
                <div className="lic-claims">
                  <span>Product: <strong>{verifyResult.product}</strong></span>
                  <span>Customer: <strong>{verifyResult.customer}</strong></span>
                  <span>Features: <strong>{verifyResult.features.length > 0 ? verifyResult.features.join(", ") : "None"}</strong></span>
                  <span>Expires: <strong>{verifyResult.expiresUtc ?? "Perpetual"}</strong></span>
                  {verifyResult.hardwareId && <span>HWID: <strong>{verifyResult.hardwareId}</strong></span>}
                </div>
              )}
            </div>
          )}
        </div>
      </div>
    </section>
  );
}
