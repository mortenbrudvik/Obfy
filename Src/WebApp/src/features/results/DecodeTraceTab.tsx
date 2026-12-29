import { useState } from "react";
import Notice from "../../components/Notice";
import { failure } from "../../interop/errorMessage";
import { strings } from "../../strings";
import type { DecodeTraceResult, PickDecodeMapResult } from "../../types/domain";

export type DecodeTraceCall = (stackTrace: string, mapPath?: string | null) => Promise<DecodeTraceResult>;
export type PickDecodeMapCall = () => Promise<PickDecodeMapResult>;

interface DecodeTraceTabProps {
  hasCurrentRunSymbols: boolean;
  decodeTrace: DecodeTraceCall;
  pickDecodeMap: PickDecodeMapCall;
}

/** Paste an obfuscated .NET stack trace and decode it against the current run's symbol map or a saved map file. */
export default function DecodeTraceTab({ hasCurrentRunSymbols, decodeTrace, pickDecodeMap }: DecodeTraceTabProps) {
  const text = strings.results.decode;
  const [input, setInput] = useState("");
  const [mapPath, setMapPath] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [result, setResult] = useState<DecodeTraceResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);

  const canDecode = input.trim().length > 0 && (hasCurrentRunSymbols || mapPath !== null) && !busy;

  const handleDecode = async () => {
    setBusy(true);
    setError(null);
    setCopied(false);
    try {
      const decoded = await decodeTrace(input, mapPath);
      setResult(decoded);
    } catch (err) {
      setError(failure(text.failed, err));
    } finally {
      setBusy(false);
    }
  };

  const handlePickMap = async () => {
    setError(null);
    try {
      const picked = await pickDecodeMap();
      if (picked.picked && picked.path) setMapPath(picked.path);
    } catch (err) {
      setError(failure(text.failed, err));
    }
  };

  const handleCopy = async () => {
    if (!result) return;
    try {
      await navigator.clipboard.writeText(result.decodedText);
      setCopied(true);
    } catch (err) {
      setError(failure(text.copyFailed, err));
    }
  };

  const handleClear = () => {
    setInput("");
    setResult(null);
    setError(null);
    setCopied(false);
  };

  return (
    <div className="decode-tab">
      <div className="decodebar">
        <span className="help">
          {mapPath ? text.fileMapLabel(mapPath) : text.currentMapLabel}
        </span>
        <div className="acts">
          <button type="button" className="btn sm" onClick={() => void handlePickMap()}>
            {text.pickMap}
          </button>
          {mapPath && hasCurrentRunSymbols && (
            <button type="button" className="btn sm" onClick={() => setMapPath(null)}>
              {text.useCurrentMap}
            </button>
          )}
        </div>
      </div>

      <label className="vh" htmlFor="decode-trace-input">{text.inputLabel}</label>
      <textarea
        id="decode-trace-input"
        className="field decode-input"
        rows={7}
        placeholder={text.placeholder}
        value={input}
        onChange={(e) => setInput(e.target.value)}
      />

      <div className="decodebar">
        <div className="acts">
          <button type="button" className="btn primary" disabled={!canDecode} onClick={() => void handleDecode()}>
            {busy ? text.decoding : text.decode}
          </button>
          <button type="button" className="btn" disabled={input.length === 0 && !result} onClick={handleClear}>
            {text.clear}
          </button>
        </div>
        {result && (
          <div className="acts">
            <span className="help" role="status">
              {text.summary(result.resolvedFrames, result.ambiguousFrames, result.unmappedFrames)}
            </span>
            <button type="button" className="btn sm" onClick={() => void handleCopy()}>
              {copied ? text.copied : text.copy}
            </button>
          </div>
        )}
      </div>

      {error && <Notice tone="error">{error}</Notice>}

      {result && (
        <pre className="code decode-output" data-testid="decoded-trace-output">
          {result.decodedText}
        </pre>
      )}
    </div>
  );
}
