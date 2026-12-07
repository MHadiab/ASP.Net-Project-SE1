import { useEffect, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { api } from './api/client'
import { holdRequest, loadHoldForm, newHoldForm, saveHoldForm, validateHoldFields } from './holdForm'
import type { HoldFields, HoldForm } from './holdForm'
import './App.css'

const holdStatuses = {
  ACTIVE: 'وجه بلوکه شده؛ منتظر قطعی‌سازی یا آزادسازی',
  CAPTURED: 'وجه قطعی شده',
  RELEASED: 'وجه آزاد شده',
  EXPIRED: 'مهلت بلوکه به پایان رسیده',
}

function App() {
  const [form, setForm] = useState(loadHoldForm)
  const [busy, setBusy] = useState<'submit' | 'refresh' | null>(null)
  const [outcome, setOutcome] = useState<'idle' | 'uncertain' | 'rejected'>(
    form.request && !form.result ? 'uncertain' : 'idle')
  const [message, setMessage] = useState('')
  const inFlight = useRef(false)
  const locked = form.request !== null

  useEffect(() => { saveHoldForm(form) }, [form])

  function updateForm(next: HoldForm) {
    saveHoldForm(next)
    setForm(next)
  }

  function changeField(field: keyof HoldFields, value: string) {
    if (locked || inFlight.current) return
    updateForm({ ...form, fields: { ...form.fields, [field]: value } })
    setMessage('')
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (inFlight.current || form.result || outcome === 'rejected') return
    const validation = form.request ? null : validateHoldFields(form.fields)
    if (validation) { setMessage(validation); return }

    const pending = { ...form, request: form.request ?? holdRequest(form.fields) }
    inFlight.current = true
    setBusy('submit')
    setMessage('')
    setOutcome('uncertain')
    updateForm(pending)
    try {
      const { data, error, response } = await api.POST('/api/v1/holds', {
        body: pending.request,
        params: { header: { 'Idempotency-Key': pending.key, 'X-Correlation-ID': pending.correlationId } },
        signal: AbortSignal.timeout(10000),
      })
      if (response.ok && data) {
        updateForm({ ...pending, result: data })
        setOutcome('idle')
      } else if (response.status >= 400 && response.status < 500 && response.status !== 408
        && response.status !== 429) {
        setOutcome('rejected')
        setMessage(error?.detail ?? error?.title ?? 'درخواست پذیرفته نشد. اطلاعات را در یک فرم تازه اصلاح کنید.')
      } else {
        setMessage('پاسخ قطعی دریافت نشد. ممکن است وجه بلوکه شده باشد؛ نتیجه را با همین درخواست بررسی کنید.')
      }
    } catch {
      setMessage('ارتباط قطع شد یا زمان انتظار تمام شد. نتیجهٔ عملیات هنوز مشخص نیست؛ همین درخواست را دوباره بررسی کنید.')
    } finally {
      inFlight.current = false
      setBusy(null)
    }
  }

  async function refreshStatus() {
    if (inFlight.current || !form.result) return
    inFlight.current = true
    setBusy('refresh')
    setMessage('')
    try {
      const { data, response } = await api.GET('/api/v1/holds/{holdId}', {
        params: { path: { holdId: form.result.hold_id }, header: { 'X-Correlation-ID': form.correlationId } },
        signal: AbortSignal.timeout(10000),
      })
      if (response.ok && data) updateForm({ ...form, result: data })
      else setMessage('به‌روزرسانی وضعیت ممکن نشد؛ آخرین پاسخ دریافت‌شده نمایش داده می‌شود.')
    } catch {
      setMessage('ارتباط برای بررسی وضعیت برقرار نشد؛ آخرین پاسخ دریافت‌شده نمایش داده می‌شود.')
    } finally {
      inFlight.current = false
      setBusy(null)
    }
  }

  function startNewForm() {
    if (inFlight.current || outcome === 'uncertain') return
    updateForm(newHoldForm())
    setOutcome('idle')
    setMessage('')
  }

  return (
    <main className="hold-page" dir="rtl" lang="fa">
      <header>
        <p className="hold-eyebrow">LabBank · دفترکل و موجودی</p>
        <h1>بلوکه‌کردن وجه</h1>
        <p>مبلغ انتقال را تا زمان قطعی‌سازی رزرو کنید. بلوکه‌کردن، ماندهٔ دفتری را تغییر نمی‌دهد.</p>
      </header>

      <form className="hold-card" onSubmit={submit} aria-busy={busy === 'submit'}>
        <fieldset disabled={locked || busy !== null}>
          <legend>اطلاعات درخواست</legend>
          <label htmlFor="account-id">شناسهٔ حساب مبدأ</label>
          <input id="account-id" dir="ltr" value={form.fields.accountId} required autoComplete="off"
            placeholder="UUID" onChange={event => changeField('accountId', event.target.value)} />
          <label htmlFor="transfer-id">شناسهٔ انتقال</label>
          <input id="transfer-id" dir="ltr" value={form.fields.transferId} required autoComplete="off"
            placeholder="UUID" onChange={event => changeField('transferId', event.target.value)} />
          <div className="hold-columns">
            <div>
              <label htmlFor="amount">مبلغ (ریال)</label>
              <input id="amount" dir="ltr" inputMode="numeric" pattern="[0-9]+" required
                value={form.fields.amount} onChange={event => changeField('amount', event.target.value)} />
            </div>
            <div>
              <label htmlFor="expires">مدت اعتبار (ثانیه)</label>
              <input id="expires" dir="ltr" type="number" min="1" max="86400" step="1" required
                value={form.fields.expiresInSeconds}
                onChange={event => changeField('expiresInSeconds', event.target.value)} />
            </div>
          </div>
          <label htmlFor="description">توضیحات (اختیاری)</label>
          <textarea id="description" rows={3} maxLength={300} value={form.fields.description}
            onChange={event => changeField('description', event.target.value)} />
        </fieldset>

        <div className="hold-actions">
          {!form.result && outcome !== 'rejected' && <button type="submit" disabled={busy !== null}>
            {busy === 'submit' ? 'در حال ارسال…' : outcome === 'uncertain' ? 'بررسی نتیجه و تلاش مجدد' : 'ثبت بلوکه'}
          </button>}
          <button type="button" className="hold-secondary" onClick={startNewForm}
            disabled={busy !== null || outcome === 'uncertain'}>فرم تازه</button>
        </div>
        {locked && <p className="hold-hint">اطلاعات این درخواست ثابت می‌ماند. برای درخواست متفاوت، فرم تازه باز کنید.</p>}
      </form>

      <section className="hold-feedback" aria-live="polite" aria-atomic="true">
        {busy === 'submit' && <p role="status">درخواست در حال ارسال است؛ منتظر پاسخ بمانید.</p>}
        {!busy && outcome === 'uncertain' && <p className="hold-uncertain" role="status">
          نتیجهٔ درخواست هنوز مشخص نیست. ارسال مجدد، همین درخواست را پیگیری می‌کند.
        </p>}
        {message && <p role={outcome === 'rejected' || !locked ? 'alert' : 'status'}>{message}</p>}
        {form.result && <article className="hold-card">
          <h2>آخرین وضعیت دریافت‌شده</h2>
          <p className="hold-state">{holdStatuses[form.result.status]}</p>
          <dl>
            <dt>شناسهٔ بلوکه</dt><dd dir="ltr">{form.result.hold_id}</dd>
            <dt>مبلغ</dt><dd>{new Intl.NumberFormat('fa-IR').format(form.result.amount.amount)} ریال</dd>
            <dt>پایان اعتبار</dt><dd>{new Date(form.result.expires_at).toLocaleString('fa-IR')}</dd>
          </dl>
          <button type="button" className="hold-secondary" onClick={refreshStatus} disabled={busy !== null}>
            {busy === 'refresh' ? 'در حال بررسی…' : 'به‌روزرسانی وضعیت'}
          </button>
        </article>}
      </section>
    </main>
  )
}

export default App
