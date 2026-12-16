<script setup lang="ts">
definePageMeta({ layout: 'admin', middleware: 'admin' })
useSeoMeta({ title: 'طرق الدفع' })

// The owner sets the transfer accounts customers pay to. Cash on delivery is always offered;
// a transfer shows at checkout only while it is switched on. The server checks every save.
type Method = { method: string, label: string, isEnabled: boolean, holder: string, account: string, note: string, updatedAtUtc: string | null }

const toast = useToast()
const { data, status, error } = useFetch<{ methods: Method[] }>('/api/admin/payment-accounts', { server: false, cache: 'no-store' })
const forms = ref<Method[]>([])
const busy = ref('')
watch(() => data.value?.methods, methods => { if (methods) forms.value = methods.map(m => ({ ...m })) }, { immediate: true })

async function save(form: Method) {
  if (busy.value) return
  busy.value = form.method
  try {
    const session = await $fetch<{ requestToken: string }>('/api/session')
    const response = await $fetch.raw<{ methods?: Method[], error?: string }>('/api/admin/payment-accounts', {
      method: 'POST', retry: 0, ignoreResponseError: true,
      headers: { RequestVerificationToken: session.requestToken },
      body: { method: form.method, isEnabled: form.isEnabled, holder: form.holder, account: form.account, note: form.note }
    })
    if (!response.ok || !response._data?.methods) throw new Error(response._data?.error || 'تعذر الحفظ.')
    data.value = { methods: response._data.methods }
    toast.success('تم حفظ ' + form.label + '.')
  } catch (e) {
    toast.error((e as Error).message)
  } finally {
    busy.value = ''
  }
}
</script>

<template>
  <div class="space-y-5">
    <section class="card p-4 sm:p-5">
      <h2 class="text-lg font-bold">طرق الدفع</h2>
      <p class="mt-1 text-sm text-gray-600">
        الدفع عند الاستلام متاح دايمًا. التحويل يظهر للزبونة في صفحة الطلب لما تفعّليه، وتشوف البيانات هذي في إيصالها.
      </p>
      <AdminReadError v-if="error" class="mt-3" :status-code="error.statusCode" />
      <p v-else-if="status === 'pending'" class="mt-3 text-sm text-gray-600">جاري التحميل…</p>
    </section>
    <form v-for="form in forms" :key="form.method" class="card grid max-w-xl gap-4 p-4 sm:p-5" @submit.prevent="save(form)">
      <div class="flex flex-wrap items-center justify-between gap-2">
        <h3 class="text-lg font-bold">{{ form.label }}</h3>
        <span class="rounded-full px-3 py-1 text-sm font-semibold"
          :class="data?.methods.find(m => m.method === form.method)?.isEnabled ? 'bg-green-100 text-green-800' : 'bg-gray-100 text-gray-700'">
          {{ data?.methods.find(m => m.method === form.method)?.isEnabled ? 'ظاهر للزبائن' : 'مخفي' }}
        </span>
      </div>
      <label class="flex min-h-11 items-center gap-2 font-semibold">
        <input v-model="form.isEnabled" type="checkbox" class="size-5"> مفعّل
      </label>
      <label class="block text-sm font-semibold">اسم صاحب الحساب
        <input v-model="form.holder" maxlength="100" class="field mt-1 block w-full" :required="form.isEnabled">
      </label>
      <label class="block text-sm font-semibold">رقم الحساب أو الهاتف
        <input v-model="form.account" maxlength="100" dir="ltr" class="field mt-1 block w-full font-mono" :required="form.isEnabled">
      </label>
      <label class="block text-sm font-semibold">ملاحظة للزبونة (اختياري)
        <textarea v-model="form.note" maxlength="300" rows="2" class="field mt-1 block w-full" placeholder="مثلاً: اسم المصرف والفرع" />
      </label>
      <div>
        <button type="submit" class="btn-primary min-h-11 px-4" :disabled="!!busy">{{ busy === form.method ? 'جاري الحفظ…' : 'حفظ' }}</button>
      </div>
    </form>
  </div>
</template>
