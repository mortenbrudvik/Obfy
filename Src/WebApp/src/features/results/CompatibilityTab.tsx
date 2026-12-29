import { useCallback, useEffect, useState } from "react";
import Notice from "../../components/Notice";
import { api } from "../../interop/api";
import { failure } from "../../interop/errorMessage";
import { strings } from "../../strings";
import type { AnalyzeRisksResult, ReflectionRisk } from "../../types/domain";

export type AnalyzeRisksCall = () => Promise<AnalyzeRisksResult>;

interface CompatibilityTabProps {
  analyzeRisks: AnalyzeRisksCall;
}

/** Shows auto-detected frameworks and pre-flight reflection compatibility risks with one-click exclusion actions. */
export default function CompatibilityTab({ analyzeRisks }: CompatibilityTabProps) {
  const text = strings.results.compatibility;
  const [busy, setBusy] = useState(true);
  const [result, setResult] = useState<AnalyzeRisksResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [statusNote, setStatusNote] = useState<string | null>(null);

  const runScan = useCallback(async () => {
    setBusy(true);
    setError(null);
    try {
      const next = await analyzeRisks();
      setResult(next);
    } catch (err) {
      setError(failure(text.failed, err));
    } finally {
      setBusy(false);
    }
  }, [analyzeRisks, text.failed]);

  useEffect(() => {
    let active = true;
    analyzeRisks()
      .then((next) => {
        if (!active) return;
        setResult(next);
        setError(null);
      })
      .catch((err) => {
        if (!active) return;
        setError(failure(text.failed, err));
      })
      .finally(() => {
        if (active) setBusy(false);
      });
    return () => {
      active = false;
    };
  }, [analyzeRisks, text.failed]);

  const handleAddExclusion = async (risk: ReflectionRisk) => {
    if (!risk.suggestedExclusionKind || !risk.suggestedExclusionPattern) return;
    setError(null);
    setStatusNote(null);
    try {
      const current = await api.settings.get();
      const fieldKey =
        risk.suggestedExclusionKind === "type"
          ? "exclusions.types"
          : risk.suggestedExclusionKind === "method"
            ? "exclusions.methods"
            : "exclusions.namespaces";
      const list =
        risk.suggestedExclusionKind === "type"
          ? current.exclusions.types
          : risk.suggestedExclusionKind === "method"
            ? current.exclusions.methods
            : current.exclusions.namespaces;

      if (!list.includes(risk.suggestedExclusionPattern)) {
        await api.settings.update({ [fieldKey]: [...list, risk.suggestedExclusionPattern] });
      }
      setStatusNote(`${text.excluded}: ${risk.suggestedExclusionPattern}`);
      await runScan();
    } catch (err) {
      setError(failure(text.excludeFailed, err));
    }
  };

  return (
    <div className="compat-tab">
      <div className="decodebar">
        <button type="button" className="btn primary" disabled={busy} onClick={() => void runScan()}>
          {busy ? text.scanning : text.scan}
        </button>
        {result && (
          <span className="help" role="status">
            {text.summary(result.totalFrameworks, result.highCount, result.mediumCount, result.infoCount)}
          </span>
        )}
      </div>

      {statusNote && <p className="help saved" role="status">{statusNote}</p>}
      {error && <Notice tone="error">{error}</Notice>}

      {result && result.assemblies.length === 0 && (
        <p className="help">{text.noAssemblies}</p>
      )}

      {result && result.assemblies.map((asm) => (
        <div key={asm.path} className="card compat-card">
          <div className="compat-head">
            <strong>{asm.name}</strong>
            <span className="help">{asm.totalTypes} types · {asm.totalMethods} methods</span>
          </div>

          {asm.error && <Notice tone="error">{asm.error}</Notice>}

          <div className="compat-section">
            <h3 className="label">{text.frameworksHeading}</h3>
            {asm.detectedFrameworks.length === 0 ? (
              <p className="help">{text.noFrameworks}</p>
            ) : (
              <ul className="compat-list">
                {asm.detectedFrameworks.map((fw) => (
                  <li key={fw.framework} className="compat-item">
                    <strong>{fw.framework}</strong>
                    <span className="help">
                      {fw.preservedTypes} types · {fw.preservedMembers} members ({fw.reasons.join(", ")})
                    </span>
                  </li>
                ))}
              </ul>
            )}
          </div>

          <div className="compat-section">
            <h3 className="label">{text.risksHeading}</h3>
            {asm.risks.length === 0 ? (
              <p className="help">{text.noRisks}</p>
            ) : (
              <ul className="compat-list">
                {asm.risks.map((risk, idx) => (
                  <li key={`${risk.category}-${risk.location}-${idx}`} className="compat-risk">
                    <div className="compat-risk-main">
                      <span className={`compat-sev sev-${risk.severity.toLowerCase()}`}>{risk.severity}</span>
                      <span className="compat-loc">{risk.location}</span>
                      <p className="compat-msg">{risk.message}</p>
                    </div>
                    {risk.suggestedExclusionKind && risk.suggestedExclusionPattern && (
                      <button
                        type="button"
                        className="btn sm"
                        disabled={busy}
                        onClick={() => void handleAddExclusion(risk)}
                      >
                        {text.addExclusion}
                      </button>
                    )}
                  </li>
                ))}
              </ul>
            )}
          </div>
        </div>
      ))}
    </div>
  );
}
