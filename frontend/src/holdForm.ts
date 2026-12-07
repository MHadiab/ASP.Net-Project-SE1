import type { components } from './api/schema'

export type HoldRequest = components['schemas']['CreateHoldRequest']
export type HoldResponse = components['schemas']['HoldResponse']
export type HoldFields = {
  accountId: string
  transferId: string
  amount: string
  expiresInSeconds: string
  description: string
}
export type HoldForm = {
  version: 1
  key: string
  correlationId: string
  fields: HoldFields
  request: HoldRequest | null
  result: HoldResponse | null
}

const storageKey = 'labbank.hold-form.v1'
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const emptyUuid = '00000000-0000-0000-0000-000000000000'

export function newHoldForm(): HoldForm {
  return {
    version: 1,
    key: crypto.randomUUID(),
    correlationId: crypto.randomUUID(),
    fields: { accountId: '', transferId: '', amount: '', expiresInSeconds: '900', description: '' },
    request: null,
    result: null,
  }
}

export function loadHoldForm(): HoldForm {
  try {
    const saved = JSON.parse(sessionStorage.getItem(storageKey) ?? 'null') as HoldForm | null
    if (saved?.version === 1 && uuid.test(saved.key) && uuid.test(saved.correlationId)
      && saved.fields && Object.values(saved.fields).length === 5
      && Object.values(saved.fields).every(value => typeof value === 'string')
      && (saved.request === null || typeof saved.request?.account_id === 'string')
      && (saved.result === null || typeof saved.result?.hold_id === 'string')) return saved
  } catch {}
  return newHoldForm()
}

export function saveHoldForm(form: HoldForm) {
  try { sessionStorage.setItem(storageKey, JSON.stringify(form)) } catch {}
}

export function validateHoldFields(fields: HoldFields): string | null {
  if (!uuid.test(fields.accountId.trim()) || fields.accountId.trim() === emptyUuid)
    return 'شناسهٔ حساب باید یک UUID معتبر و غیرخالی باشد.'
  if (!uuid.test(fields.transferId.trim()) || fields.transferId.trim() === emptyUuid)
    return 'شناسهٔ انتقال باید یک UUID معتبر و غیرخالی باشد.'
  if (!/^\d+$/.test(fields.amount) || !Number.isSafeInteger(Number(fields.amount)) || Number(fields.amount) <= 0)
    return 'مبلغ را به‌صورت عدد صحیح مثبت و حداکثر ۹۰۰۷۱۹۹۲۵۴۷۴۰۹۹۱ ریال وارد کنید.'
  if (!/^\d+$/.test(fields.expiresInSeconds) || Number(fields.expiresInSeconds) < 1
    || Number(fields.expiresInSeconds) > 86400)
    return 'مدت اعتبار باید عدد صحیحی بین ۱ تا ۸۶۴۰۰ ثانیه باشد.'
  if (fields.description.length > 300) return 'توضیحات نباید بیشتر از ۳۰۰ نویسه باشد.'
  return null
}

export function holdRequest(fields: HoldFields): HoldRequest {
  return {
    account_id: fields.accountId.trim(),
    transfer_id: fields.transferId.trim(),
    amount: { amount: Number(fields.amount), currency: 'IRR' },
    expires_in_seconds: Number(fields.expiresInSeconds),
    description: fields.description,
  }
}
