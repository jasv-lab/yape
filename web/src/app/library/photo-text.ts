import { Photo } from './library'

/**
 * The capture details in one line: date · camera · lens · 1/250 s · f/2.8 · ISO 400 · 35 mm. Exports and
 * edits from other tools often carry no EXIF at all (a JFIF header and the pixels), so that's said plainly
 * instead of leaving a blank.
 */
export function exifLine(p: Photo): string {
  const parts = [
    p.takenAt?.replace('T', ' '),
    p.camera,
    p.lens,
    p.exposure && `${p.exposure} s`,
    p.aperture && `f/${p.aperture}`,
    p.iso && `ISO ${p.iso}`,
    p.focalLength && `${p.focalLength} mm`,
  ].filter(Boolean)
  return parts.length ? parts.join(' · ') : 'No EXIF in this file (an export or edit, probably)'
}
