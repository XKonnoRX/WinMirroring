import { ReactNode, useEffect, useState } from 'react'

/** A switch with its label and, under it, the sentence that explains what it does. */
export function Toggle({
  checked,
  onChange,
  label,
  hint,
  disabled,
}: {
  checked: boolean
  onChange: (value: boolean) => void
  label: ReactNode
  hint?: ReactNode
  disabled?: boolean
}) {
  return (
    <div className={`row${disabled ? ' is-disabled' : ''}`}>
      <button
        type="button"
        role="switch"
        aria-checked={checked}
        className={`switch${checked ? ' is-on' : ''}`}
        disabled={disabled}
        onClick={() => onChange(!checked)}
      >
        <span className="switch-knob" />
      </button>
      <div className="row-text">
        <span className="row-label" onClick={() => !disabled && onChange(!checked)}>
          {label}
        </span>
        {hint && <p className="hint">{hint}</p>}
      </div>
    </div>
  )
}

/**
 * A number the app only hears about once it is settled: while it is being typed the box keeps whatever is in it,
 * so a half-typed value is never saved.
 */
export function Num({
  value,
  onChange,
  label,
  hint,
  suffix,
  disabled,
}: {
  value: number
  onChange: (value: number) => void
  label: ReactNode
  hint?: ReactNode
  suffix?: string
  disabled?: boolean
}) {
  const [text, setText] = useState(String(value))
  useEffect(() => setText(String(value)), [value])

  const commit = () => {
    const parsed = Number.parseInt(text, 10)
    if (Number.isFinite(parsed) && parsed !== value) onChange(parsed)
    else setText(String(value))
  }

  return (
    <div className={`row is-field${disabled ? ' is-disabled' : ''}`}>
      <div className="row-text">
        <span className="row-label">{label}</span>
        {hint && <p className="hint">{hint}</p>}
      </div>
      <span className="row-input">
        <input
          className="field is-number"
          inputMode="numeric"
          value={text}
          disabled={disabled}
          onChange={(e) => setText(e.target.value)}
          onBlur={commit}
          onKeyDown={(e) => e.key === 'Enter' && commit()}
        />
        {suffix && <span className="suffix">{suffix}</span>}
      </span>
    </div>
  )
}

export function Text({
  value,
  onChange,
  label,
  hint,
  placeholder,
  trailing,
}: {
  value: string
  onChange: (value: string) => void
  label: ReactNode
  hint?: ReactNode
  placeholder?: string
  trailing?: ReactNode
}) {
  const [text, setText] = useState(value)
  useEffect(() => setText(value), [value])

  return (
    <div className="row is-field">
      <div className="row-text">
        <span className="row-label">{label}</span>
        {hint && <p className="hint">{hint}</p>}
      </div>
      <span className="row-input">
        <input
          className="field"
          value={text}
          placeholder={placeholder}
          onChange={(e) => setText(e.target.value)}
          onBlur={() => text !== value && onChange(text)}
          onKeyDown={(e) => e.key === 'Enter' && text !== value && onChange(text)}
        />
        {trailing}
      </span>
    </div>
  )
}

/**
 * Puts `value` on the clipboard, and shows a tick for a moment if it got there. The page is served over https
 * (winmirroring.local), so the async clipboard API is there; a hidden textarea covers a refusal.
 */
export function CopyButton({ value, title = 'Копировать' }: { value: string; title?: string }) {
  const [done, setDone] = useState(false)

  const copy = async () => {
    let copied = false
    try {
      await navigator.clipboard.writeText(value)
      copied = true
    } catch {
      const area = document.createElement('textarea')
      area.value = value
      area.style.position = 'fixed'
      area.style.opacity = '0'
      document.body.appendChild(area)
      area.select()
      try {
        copied = document.execCommand('copy')
      } catch {
        /* nothing more to try */
      }
      document.body.removeChild(area)
    }
    if (!copied) return
    setDone(true)
    window.setTimeout(() => setDone(false), 1200)
  }

  return (
    <button
      type="button"
      className={`copy${done ? ' is-done' : ''}`}
      title={title}
      aria-label={title}
      disabled={!value}
      onClick={() => void copy()}
    >
      {done ? (
        <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true">
          <path d="M13 4.5 6.5 11 3 7.5" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" />
        </svg>
      ) : (
        <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true">
          <rect x="5.5" y="5.5" width="8" height="8" rx="1.5" fill="none" stroke="currentColor" strokeWidth="1.4" />
          <path d="M10.5 5.5V4A1.5 1.5 0 0 0 9 2.5H3.5A1.5 1.5 0 0 0 2 4v5.5A1.5 1.5 0 0 0 3.5 11H5" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" />
        </svg>
      )}
    </button>
  )
}

export function Choice({
  value,
  options,
  onChange,
  label,
  hint,
  disabled,
}: {
  value: string
  options: { value: string; label: string }[]
  onChange: (value: string) => void
  label: ReactNode
  hint?: ReactNode
  disabled?: boolean
}) {
  return (
    <div className={`row is-field${disabled ? ' is-disabled' : ''}`}>
      <div className="row-text">
        <span className="row-label">{label}</span>
        {hint && <p className="hint">{hint}</p>}
      </div>
      <span className="row-input">
        <select className="field is-select" value={value} disabled={disabled} onChange={(e) => onChange(e.target.value)}>
          {options.map((option) => (
            <option key={option.value} value={option.value}>
              {option.label}
            </option>
          ))}
        </select>
      </span>
    </div>
  )
}

export function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="section">
      <h2>{title}</h2>
      {children}
    </section>
  )
}
