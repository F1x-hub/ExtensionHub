// Extension versions as Chrome reads them: one to four numbers with dots.

const VERSION = /^\d{1,9}(\.\d{1,9}){0,3}$/;

export function isVersion(value: unknown): value is string {
  return typeof value === 'string' && VERSION.test(value);
}

/** Negative, zero or positive, like a sort callback. Missing parts are zeros. */
export function compareVersions(first: string, second: string): number {
  const a = first.split('.').map(Number);
  const b = second.split('.').map(Number);
  for (let index = 0; index < 4; index += 1) {
    const difference = (a[index] ?? 0) - (b[index] ?? 0);
    if (difference !== 0) return difference;
  }
  return 0;
}

/** True only for two readable versions that are equal. */
export function sameVersion(first: string | null | undefined, second: string | null | undefined): boolean {
  return isVersion(first) && isVersion(second) && compareVersions(first, second) === 0;
}
