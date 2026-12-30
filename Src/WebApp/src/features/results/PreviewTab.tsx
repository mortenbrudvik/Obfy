import { useEffect, useState } from "react";
import Notice from "../../components/Notice";
import Select from "../../components/Select";
import { failure } from "../../interop/errorMessage";
import { strings } from "../../strings";
import type { PreviewResult } from "../../types/domain";

interface PreviewTabProps {
  /** The output assemblies the host will decompile; it refuses any other path. */
  paths: readonly string[];
  /** The assembly the host already decompiled, if any. */
  selectedPath: string | null;
  /** Advances whenever a new run replaces the results; clears cached preview even if paths stay identical. */
  symbolsGeneration?: number;
  getPreview: (path: string) => Promise<PreviewResult>;
}

type Loaded = {
  path: string;
  text: string;
  error: string | null;
  originalPath: string | null;
  originalText: string | null;
  originalError: string | null;
};

type ViewMode = "obfuscated" | "sideBySide";

const baseName = (path: string) => path.split(/[\\/]/).pop() || path;
const initialChoice = (paths: readonly string[], selectedPath: string | null) =>
  selectedPath && paths.includes(selectedPath) ? selectedPath : "";
const countLines = (value: string) => (value.length === 0 ? 0 : value.split("\n").length);

/** The decompiled C# of one output assembly, with optional side-by-side Before vs. After inspection. */
export default function PreviewTab({ paths, selectedPath, symbolsGeneration = 0, getPreview }: PreviewTabProps) {
  const text = strings.results.preview;
  const pathsKey = paths.join("\0");
  const [chosen, setChosen] = useState<string>(() => initialChoice(paths, selectedPath));
  const [loaded, setLoaded] = useState<Loaded | null>(null);
  const [viewMode, setViewMode] = useState<ViewMode>("sideBySide");
  // Asking for the same assembly again changes nothing the effect depends on, so a retry counts attempts.
  const [attempt, setAttempt] = useState(0);
  const [seen, setSeen] = useState({ pathsKey, selectedPath, symbolsGeneration });

  const contextChanged = seen.pathsKey !== pathsKey || seen.symbolsGeneration !== symbolsGeneration;
  if (contextChanged || seen.selectedPath !== selectedPath) {
    setSeen({ pathsKey, selectedPath, symbolsGeneration });
    const nextChosen = initialChoice(paths, selectedPath);
    if (contextChanged) {
      setChosen(nextChosen);
      setLoaded(null);
    } else if ((!chosen || !paths.includes(chosen)) && nextChosen !== chosen) {
      setChosen(nextChosen);
      setLoaded(null);
    }
  }

  useEffect(() => {
    if (!chosen) return;
    let cancelled = false;
    getPreview(chosen).then(
      (result) => {
        if (!cancelled) {
          setLoaded({
            path: chosen,
            text: result.text,
            error: result.error,
            originalPath: result.originalPath ?? null,
            originalText: result.originalText ?? null,
            originalError: result.originalError ?? null,
          });
        }
      },
      (err) => {
        if (!cancelled) {
          setLoaded({
            path: chosen,
            text: "",
            error: failure(text.failed, err),
            originalPath: null,
            originalText: null,
            originalError: null,
          });
        }
      },
    );
    return () => {
      cancelled = true;
    };
  }, [chosen, attempt, pathsKey, symbolsGeneration, getPreview, text.failed]);

  // What is shown is what was decompiled for the assembly in the box; a stale answer is never shown for another one.
  const current = loaded && loaded.path === chosen ? loaded : null;
  const retry = () => {
    setLoaded(null);
    setAttempt((count) => count + 1);
  };

  if (paths.length === 0) return <p className="help">{text.noAssemblies}</p>;

  const hasOriginal = Boolean(current && !current.error && (current.originalText !== null || current.originalError !== null));
  const showSideBySide = hasOriginal && viewMode === "sideBySide";
  const origLines = current?.originalText ? countLines(current.originalText) : 0;
  const obfLines = current?.text ? countLines(current.text) : 0;
  const expansion = origLines > 0 ? (obfLines / origLines).toFixed(1) : null;

  return (
    <>
      <div className="row previewbar">
        <label htmlFor="preview-assembly" className="previewlabel">{text.assembly}</label>
        <Select
          id="preview-assembly"
          value={chosen}
          onChange={setChosen}
          options={[
            ...(chosen ? [] : [{ value: "", label: text.choose }]),
            ...paths.map((path) => ({ value: path, label: baseName(path) })),
          ]}
        />
        {hasOriginal && (
          <div className="preview-mode" role="group" aria-label="Preview view mode">
            <button
              type="button"
              className={`btn${viewMode === "sideBySide" ? " btn-primary" : ""}`}
              aria-pressed={viewMode === "sideBySide"}
              onClick={() => setViewMode("sideBySide")}
            >
              Side-by-Side
            </button>
            <button
              type="button"
              className={`btn${viewMode === "obfuscated" ? " btn-primary" : ""}`}
              aria-pressed={viewMode === "obfuscated"}
              onClick={() => setViewMode("obfuscated")}
            >
              Obfuscated Only
            </button>
          </div>
        )}
        {hasOriginal && expansion && (
          <span className="preview-diff-pill" data-testid="preview-diff-stats">
            {origLines} → {obfLines} lines ({expansion}x)
          </span>
        )}
        <span className="help">{text.help}</span>
      </div>
      {chosen && !current && <p className="help" role="status">{text.decompiling}</p>}
      {current?.error && (
        <>
          <Notice tone="error">{current.error}</Notice>
          <div>
            <button type="button" className="btn" onClick={retry}>
              {text.tryAgain}
            </button>
          </div>
        </>
      )}
      {current && !current.error && showSideBySide && (
        <div className="preview-split" data-testid="preview-side-by-side">
          <div className="preview-pane">
            <div className="preview-pane-head">
              <strong>Original (Before)</strong>
              <span className="help">{current.originalPath ? baseName(current.originalPath) : ""}</span>
            </div>
            {current.originalError ? (
              <Notice tone="warn">{current.originalError}</Notice>
            ) : (
              <pre
                className="code"
                role="region"
                tabIndex={0}
                aria-label={`Original: ${current.originalPath ? baseName(current.originalPath) : baseName(current.path)}`}
              >
                {current.originalText || text.empty}
              </pre>
            )}
          </div>
          <div className="preview-pane">
            <div className="preview-pane-head">
              <strong>Obfuscated (After)</strong>
              <span className="help">{baseName(current.path)}</span>
            </div>
            <pre className="code" role="region" tabIndex={0} aria-label={`${text.assembly}: ${baseName(current.path)}`}>
              {current.text || text.empty}
            </pre>
          </div>
        </div>
      )}
      {current && !current.error && !showSideBySide && (
        <pre className="code" role="region" tabIndex={0} aria-label={`${text.assembly}: ${baseName(current.path)}`}>
          {current.text || text.empty}
        </pre>
      )}
    </>
  );
}
