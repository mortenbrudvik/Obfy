import { useEffect, useId, useLayoutEffect, useRef, useState, type MouseEvent } from "react";
import Notice from "../../components/Notice";
import { api } from "../../interop/api";
import { errorMessage } from "../../interop/errorMessage";
import { strings } from "../../strings";
import markUrl from "../../assets/obfy-mark.png";
import { useAbout } from "./useAbout";
import "../../components/components.css";
import "./About.css";

interface AboutDialogProps {
  open: boolean;
  onClose: () => void;
}

/** How long the Copy button shows "Copied" before going back to "Copy". */
const COPIED_RESET_MS = 1400;

/**
 * The About dialog: a modal built on the ConfirmDialog accessibility pattern (Escape closes, Tab is trapped across the
 * controls, focus is restored on close, a backdrop click closes). It reads `app.about` when it opens and never supplies
 * a URL: every link sends an allowlisted id to the host, which opens the browser.
 */
export default function AboutDialog({ open, onClose }: AboutDialogProps) {
  const titleId = useId();
  const dialogRef = useRef<HTMLDivElement>(null);
  const closeRef = useRef<HTMLButtonElement>(null);
  const latestClose = useRef(onClose);
  useLayoutEffect(() => {
    latestClose.current = onClose;
  });

  const { info } = useAbout(open);
  const [linkError, setLinkError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);
  const copyTimer = useRef<ReturnType<typeof setTimeout> | null>(null);

  // Forget a stale "Copied" flash and any link error when the dialog opens afresh. This adjusts state to a changed
  // prop during render (React's recommended pattern), not in an effect.
  const [wasOpen, setWasOpen] = useState(open);
  if (wasOpen !== open) {
    setWasOpen(open);
    if (open) {
      setLinkError(null);
      setCopied(false);
    }
  }

  useEffect(() => {
    return () => {
      if (copyTimer.current) clearTimeout(copyTimer.current);
    };
  }, []);

  useEffect(() => {
    if (!open) return;
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    closeRef.current?.focus();

    const focusables = () =>
      Array.from(
        dialogRef.current?.querySelectorAll<HTMLElement>(
          'button:not([disabled]), a[href], [tabindex]:not([tabindex="-1"])',
        ) ?? [],
      );

    const onKeyDown = (event: globalThis.KeyboardEvent) => {
      if (event.key === "Escape") {
        event.preventDefault();
        event.stopPropagation();
        latestClose.current();
        return;
      }

      if (event.key !== "Tab") return;

      const items = focusables();
      if (items.length === 0) {
        event.preventDefault();
        return;
      }

      const first = items[0];
      const last = items[items.length - 1];
      const active = document.activeElement as HTMLElement | null;
      const inDialog = dialogRef.current?.contains(active) ?? false;
      const index = active ? items.indexOf(active) : -1;

      if (!inDialog || index === -1) {
        event.preventDefault();
        (event.shiftKey ? last : first).focus();
      } else if (event.shiftKey && active === first) {
        event.preventDefault();
        last.focus();
      } else if (!event.shiftKey && active === last) {
        event.preventDefault();
        first.focus();
      }
    };
    window.addEventListener("keydown", onKeyDown, true);
    return () => {
      window.removeEventListener("keydown", onKeyDown, true);
      if (previous?.isConnected) previous.focus();
    };
  }, [open]);

  if (!open) return null;

  const version = info?.version ?? "";
  const runtime = info?.runtime ?? "";
  const os = info?.os ?? "";

  const openGuide = () => {
    setLinkError(null);
    void (async () => {
      try {
        await api.app.openGuide();
      } catch (err) {
        setLinkError(errorMessage(err));
      }
    })();
  };

  const openLink = (linkId: string) => {
    setLinkError(null);
    void (async () => {
      try {
        await api.app.openLink(linkId);
      } catch (err) {
        setLinkError(errorMessage(err));
      }
    })();
  };

  const onCopy = () => {
    const text = [
      `Obfy ${version}`,
      `Runtime: ${runtime}`,
      `OS: ${os}`,
      `Interface: ${strings.about.interfaceValue}`,
      `License: ${strings.about.licenseValue}`,
    ].join("\n");
    void (async () => {
      try {
        await navigator.clipboard?.writeText(text);
      } catch {
        // No clipboard, or the user denied it: still flash "Copied" so the button feels alive.
      }
      setCopied(true);
      if (copyTimer.current) clearTimeout(copyTimer.current);
      copyTimer.current = setTimeout(() => setCopied(false), COPIED_RESET_MS);
    })();
  };

  const onBackdropMouseDown = (event: MouseEvent<HTMLDivElement>) => {
    if (event.target === event.currentTarget) onClose();
  };

  return (
    <div className="dialog-backdrop" onMouseDown={onBackdropMouseDown}>
      <div ref={dialogRef} className="about-dialog" role="dialog" aria-modal="true" aria-labelledby={titleId}>
        <div className="about-bar">
          <div className="about-bar-title" id={titleId}>
            {strings.about.title}
          </div>
          <button type="button" className="about-x" aria-label={strings.about.close} onClick={onClose}>
            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" aria-hidden="true">
              <path d="M6 6l12 12M18 6L6 18" />
            </svg>
          </button>
        </div>

        <div className="about-body">
          <div className="about-idrow">
            <img className="about-mark" src={markUrl} width={60} height={60} alt="" />
            <div>
              <div className="about-name">
                <h3 className="about-wordmark">Obfy</h3>
                {version && <span className="about-pill">{version}</span>}
              </div>
              <div className="about-sub">{strings.about.tagline}</div>
            </div>
          </div>

          <p className="about-intro">{strings.about.intro}</p>

          <div className="about-links">
            <button type="button" className="about-link" onClick={openGuide}>
              <svg viewBox="0 0 24 24" aria-hidden="true">
                <path d="M4 5a2 2 0 0 1 2-2h9l5 5v11a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2z" />
                <path d="M14 3v5h5" />
              </svg>
              {strings.about.links.guide}
            </button>
            <button type="button" className="about-link" onClick={() => openLink("repository")}>
              <svg viewBox="0 0 24 24" aria-hidden="true">
                <path d="M9 19c-4 1.4-4-2-6-2.5M15 21v-3.5c0-1 .1-1.4-.5-2 2.8-.3 5.5-1.4 5.5-6a4.6 4.6 0 0 0-1.3-3.2 4.3 4.3 0 0 0-.1-3.2s-1-.3-3.4 1.3a11.8 11.8 0 0 0-6.4 0C6 .4 5 .7 5 .7a4.3 4.3 0 0 0-.1 3.2A4.6 4.6 0 0 0 3.5 7c0 4.6 2.7 5.7 5.5 6-.4.4-.5.9-.5 1.6V21" />
              </svg>
              {strings.about.links.repository}
            </button>
            <button type="button" className="about-link" onClick={() => openLink("issues")}>
              <svg viewBox="0 0 24 24" aria-hidden="true">
                <path d="M12 9v4M12 17h.01" />
                <path d="M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z" />
              </svg>
              {strings.about.links.issues}
            </button>
          </div>

          {linkError && (
            <div className="about-notice">
              <Notice tone="warn">{linkError}</Notice>
            </div>
          )}

          <div className="about-details">
            <div className="about-dhead">
              <span className="about-dhead-label">{strings.about.buildTitle}</span>
              <button type="button" className={copied ? "about-copy ok" : "about-copy"} onClick={onCopy}>
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" aria-hidden="true">
                  <rect x="9" y="9" width="11" height="11" rx="2" />
                  <path d="M5 15V5a2 2 0 0 1 2-2h8" />
                </svg>
                {copied ? strings.about.copied : strings.about.copy}
              </button>
            </div>
            <dl className="about-kv">
              <dt>{strings.about.fields.version}</dt>
              <dd>{version}</dd>
              <dt>{strings.about.fields.runtime}</dt>
              <dd>{runtime}</dd>
              <dt>{strings.about.fields.os}</dt>
              <dd>{os}</dd>
              <dt>{strings.about.fields.interface}</dt>
              <dd>{strings.about.interfaceValue}</dd>
              <dt>{strings.about.fields.license}</dt>
              <dd>{strings.about.licenseValue}</dd>
            </dl>
          </div>

          <div className="about-legal">
            <div>{strings.about.legalLicense}</div>
            <div>{strings.about.legalThirdParty}</div>
          </div>
        </div>

        <div className="about-foot">
          <div className="about-made">
            {strings.about.madeBy}{" "}
            <button type="button" className="about-made-link" onClick={() => openLink("homepage")}>
              {strings.about.author}
            </button>
          </div>
          <button ref={closeRef} type="button" className="about-close" onClick={onClose}>
            {strings.about.close}
          </button>
        </div>
      </div>
    </div>
  );
}
