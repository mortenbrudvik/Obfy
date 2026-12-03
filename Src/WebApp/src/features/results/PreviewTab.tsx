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

type Loaded = { path: string; text: string; error: string | null };

const baseName = (path: string) => path.split(/[\\/]/).pop() || path;
const initialChoice = (paths: readonly string[], selectedPath: string | null) =>
  selectedPath && paths.includes(selectedPath) ? selectedPath : "";

/** The decompiled C# of one output assembly. Nothing is decompiled until one is chosen. */
export default function PreviewTab({ paths, selectedPath, symbolsGeneration = 0, getPreview }: PreviewTabProps) {
  const text = strings.results.preview;
  const pathsKey = paths.join("\0");
  const [chosen, setChosen] = useState<string>(() => initialChoice(paths, selectedPath));
  const [loaded, setLoaded] = useState<Loaded | null>(null);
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
        if (!cancelled) setLoaded({ path: chosen, text: result.text, error: result.error });
      },
      (err) => {
        if (!cancelled) setLoaded({ path: chosen, text: "", error: failure(text.failed, err) });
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
      {current && !current.error && (
        <pre className="code" role="region" tabIndex={0} aria-label={`${text.assembly}: ${baseName(current.path)}`}>
          {current.text || text.empty}
        </pre>
      )}
    </>
  );
}
