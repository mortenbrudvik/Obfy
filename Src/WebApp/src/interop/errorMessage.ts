import { strings } from "../strings";

/** The message of a failed bridge call, or a generic one. */
export function errorMessage(err: unknown): string {
  return err instanceof Error && err.message ? err.message : strings.error.unknown;
}

/** The structured error code of an `ApiClientError`, or null when unavailable. */
export function errorCode(err: unknown): string | null {
  if (err instanceof Error && "code" in err) {
    const code = (err as { code?: unknown }).code;
    return typeof code === "string" && code ? code : null;
  }
  return null;
}

/** "Could not save the settings (read-only)." — what was attempted, then why it failed. */
export function failure(action: string, err: unknown): string {
  const reason = errorMessage(err);
  return `${action} (${reason.replace(/\.$/, "")}).`;
}
