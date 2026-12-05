import { randomUUID } from 'node:crypto';
import { expect, test, type APIRequestContext, type Locator, type Page, type Response } from '@playwright/test';
import { loginViaApi } from '../functional/helpers/auth';
import { csrfAwareRequest } from '../functional/helpers/csrf';

const core = '/api/v1/core';
const formPath = core + '/forms';

function tenantHeaders(actor: 'SYNTHETIC' | 'FOREIGN'): Record<string, string> {
  const slug = process.env[`COGLATAS_AQ_${actor}_TENANT_SLUG`];
  return slug ? { 'X-Tenant-Slug': slug } : {};
}

test.use({ extraHTTPHeaders: tenantHeaders('SYNTHETIC') });

function fixture(key: string): string {
  const value = process.env[`COGLATAS_AQ_${key}`];
  if (!value) throw new Error(`Missing AQ authoring fixture setting COGLATAS_AQ_${key}.`);
  return value;
}

function credentials(actor: 'SYNTHETIC' | 'FOREIGN') {
  const email = fixture(`${actor}_EMAIL`);
  if (!email.toLowerCase().endsWith('@example.test')) throw new Error('AQ authoring requires synthetic accounts.');
  return { email, password: fixture(`${actor}_PASSWORD`) };
}

async function readTenant(api: APIRequestContext, slug: string): Promise<string> {
  const response = await api.get('/api/tenants/current');
  expect(response.status()).toBe(200);
  const tenant = await response.json() as { tenantId: string };
  expect(tenant).toMatchObject({ tenantSlug: slug, isAvailable: true, isPlatformScope: false });
  expect(tenant.tenantId).toMatch(/^[0-9a-f-]{36}$/i);
  return tenant.tenantId;
}

function observe(page: Page, method: string, path: string): Promise<Response> {
  return page.waitForResponse(response =>
    response.request().method() === method && new URL(response.url()).pathname === path, { timeout: 25_000 })
    .catch((cause: unknown) => { throw new Error(`The browser did not complete ${method} ${path}.`, { cause }); });
}

async function readData<T>(response: Response, status: number): Promise<T> {
  expect(response.status()).toBe(status);
  return (await response.json() as { data: T }).data;
}

async function readSavedWorkspaceDraft(page: Page, formId: string) {
  await expect(page.getByText('下書きを保存しました。', { exact: true })).toBeVisible();
  const response = await page.request.get(`${formPath}/${formId}/question-draft`);
  expect(response.status()).toBe(200);
  const { data } = await response.json() as { data: { revision: number; questions: { field: { fieldKey: string; label: string; options?: { optionKey: string; label: string; labelTranslations?: { ja?: string } }[] } }[] } };
  expect(data.revision).toBeGreaterThan(0);
  return data;
}

async function editWithKeyboard(row: Locator, label: string) {
  const input = row.getByRole('textbox', { name: '設問 1', exact: true });
  await input.fill(label.slice(0, -1));
  await input.press('End');
  await input.press(label.at(-1)!);
  await expect(input).toHaveValue(label);
  const summary = row.locator('summary');
  await summary.press('Enter');
  await expect(row.locator('details')).toHaveAttribute('open', '');
  const minimum = row.locator('[data-setting="minLength"]');
  await minimum.press('3');
  await expect(minimum).toHaveValue('3');
}

async function readPublication(page: Page, formId: string, fields: unknown[], draftRevision: number, click: () => Promise<void>) {
  const versionsPath = `${formPath}/${formId}/versions`;
  const publication = observe(page, 'POST', versionsPath);
  await click();
  const response = await publication;
  const { id, versionNo } = await readData<{ id: string; versionNo: number }>(response, 201);
  expect(response.request().postDataJSON()).toMatchObject({ action: 'publish', expectedDraftRevision: draftRevision });
  expect(versionNo).toBe(1);

  const persisted = await page.request.get(`${versionsPath}/${id}`);
  expect(persisted.status()).toBe(200);
  const { data } = await persisted.json();
  expect(data.fields).toMatchObject(fields);
  return id;
}

test('authors and publishes a generic survey and Event common survey through the shared editor', async ({ page, browser }) => {
  test.setTimeout(90_000);
  // The disposable backend fixture grants the operator authoring and publication
  // within this Workspace and Event. The foreign actor belongs to a separate Tenant.
  const workspaceId = encodeURIComponent(fixture('WORKSPACE_ID'));
  const eventId = encodeURIComponent(fixture('EVENT_ID'));
  const projectId = fixture('EVENT_PROJECT_ID');
  const primaryTenantSlug = fixture('SYNTHETIC_TENANT_SLUG');
  const foreignTenantSlug = fixture('FOREIGN_TENANT_SLUG');
  expect(foreignTenantSlug).not.toBe(primaryTenantSlug);
  const suffix = randomUUID();
  const workspaceTitle = `Synthetic workspace survey ${suffix}`;
  const eventTitle = `Synthetic Event survey ${suffix}`;
  await loginViaApi(page.request, credentials('SYNTHETIC'));
  const primaryTenant = await readTenant(page.request, primaryTenantSlug);

  await page.goto(`/app/workspaces/${workspaceId}/survey-forms`);
  await page.getByRole('textbox', { name: 'アンケート名', exact: true }).fill(workspaceTitle);
  const workspaceCreate = observe(page, 'POST', formPath);
  await page.getByRole('button', { name: '下書きを作成', exact: true }).click();
  const workspaceCreated = await workspaceCreate;
  const workspaceForm = await readData<{ id: string }>(workspaceCreated, 201);
  expect(workspaceCreated.request().postDataJSON()).toEqual({
    owner: { scopeType: 'workspace', scopeId: workspaceId }, purpose: 'survey', title: workspaceTitle,
  });
  await page.getByRole('button', { name: `下書きを編集 · ${workspaceTitle}`, exact: true }).click();
  await page.getByRole('button', { name: '自由記述の設問を追加', exact: true }).click();
  const workspaceRow = page.locator('app-aq-workspace-draft-editor app-aq-common-question-row');
  await editWithKeyboard(workspaceRow, 'Workspace common review');
  await readSavedWorkspaceDraft(page, workspaceForm.id);
  await page.getByRole('button', { name: '自由記述の設問を追加', exact: true }).click();
  await workspaceRow.nth(1).getByRole('textbox', { name: '設問 2', exact: true }).fill('First after reorder');
  const beforeMove = await readSavedWorkspaceDraft(page, workspaceForm.id);
  await page.getByRole('button', { name: '設問 2 上へ移動', exact: true }).press('Enter');
  await expect(page.getByRole('button', { name: '設問 1 下へ移動', exact: true })).toBeFocused();
  const workspaceDraft = await readSavedWorkspaceDraft(page, workspaceForm.id);
  const reorderedFields = [beforeMove.questions[1].field, beforeMove.questions[0].field];
  expect(workspaceDraft.questions.map(question => question.field)).toEqual(reorderedFields);

  const staleSave = await csrfAwareRequest(page.request, 'PUT', `${formPath}/${workspaceForm.id}/question-draft`, {
    data: { expectedVersionNo: beforeMove.revision, fields: beforeMove.questions.map(question => question.field) },
  });
  expect(staleSave.status()).toBe(409);

  await page.evaluate(() => localStorage.setItem('coglatas.locale', 'en'));
  await page.reload();
  await page.getByRole('button', { name: `Edit draft · ${workspaceTitle}`, exact: true }).click();
  await expect(workspaceRow.nth(0).getByRole('textbox', { name: 'Question 1', exact: true })).toHaveValue('First after reorder');
  await expect(workspaceRow.nth(1).getByRole('textbox', { name: 'Question 2', exact: true })).toHaveValue('Workspace common review');
  await expect(page.getByRole('button', { name: 'Question 1 Move up', exact: true })).toBeDisabled();
  await page.evaluate(() => localStorage.setItem('coglatas.locale', 'ja'));
  await page.reload();
  await page.getByRole('button', { name: `下書きを編集 · ${workspaceTitle}`, exact: true }).click();
  await expect(workspaceRow.nth(0).getByRole('textbox', { name: '設問 1', exact: true })).toHaveValue('First after reorder');
  await expect(workspaceRow.nth(1).getByRole('textbox', { name: '設問 2', exact: true })).toHaveValue('Workspace common review');
  await page.getByRole('button', { name: '初回公開を確認', exact: true }).click();
  await readPublication(page, workspaceForm.id, [
    { fieldKey: reorderedFields[0].fieldKey, label: 'First after reorder' },
    { fieldKey: reorderedFields[1].fieldKey, label: 'Workspace common review', constraints: { minLength: 3 } },
  ], workspaceDraft.revision, () =>
    page.getByRole('button', { name: '保存した設問を公開', exact: true }).click());

  await page.goto(`/app/aq/manage/${eventId}`);
  const eventFormTitle = page.getByRole('textbox', { name: '新しいフォーム名', exact: true });
  const setReception = page.getByRole('button', { name: '受付を設定', exact: true });
  await expect(eventFormTitle.or(setReception)).toBeVisible();
  if (await setReception.isVisible()) {
    await page.getByRole('textbox', { name: '受付開始', exact: true }).fill(new Date(Date.now() - 120_000).toISOString());
    await page.getByRole('textbox', { name: '受付終了', exact: true }).fill(new Date(Date.now() + 600_000).toISOString());
    await page.getByRole('textbox', { name: '公開プログラムの時間帯', exact: true }).fill('UTC');
    const configuring = observe(page, 'PATCH', `${core}/events/${eventId}/feedback-settings`);
    await setReception.click();
    expect((await configuring).status()).toBe(200);
  }
  await eventFormTitle.fill(eventTitle);
  const eventCreate = observe(page, 'POST', formPath);
  await page.getByRole('button', { name: '共通フォームを追加', exact: true }).click();
  const eventCreated = await eventCreate;
  const eventForm = await readData<{ id: string }>(eventCreated, 201);
  expect(eventCreated.request().postDataJSON()).toEqual({
    owner: { scopeType: 'project', scopeId: projectId }, purpose: 'survey', title: eventTitle,
  });
  await expect(page.getByTestId('aq-common-form')).toHaveValue(eventForm.id);
  await page.getByRole('textbox', { name: '質問文', exact: true }).fill('Event draft question');
  await page.getByRole('button', { name: '設問を追加', exact: true }).click();
  const eventRow = page.locator('app-aq-common-question-row');
  await editWithKeyboard(eventRow, 'Event common review');
  const eventDraftPath = `${formPath}/${eventForm.id}/question-draft`;
  const eventSave = observe(page, 'PUT', eventDraftPath);
  await page.getByTestId('aq-save-question-draft').click();
  const eventDraft = await readData<{ revision: number }>(await eventSave, 200);

  const foreign = await browser.newContext({
    baseURL: fixture('SYNTHETIC_ORIGIN'),
    extraHTTPHeaders: tenantHeaders('FOREIGN'),
  });
  try {
    const foreignApi = foreign.request;
    await loginViaApi(foreignApi, credentials('FOREIGN'));
    expect(await readTenant(foreignApi, foreignTenantSlug)).not.toBe(primaryTenant);
    const deniedReorder = await csrfAwareRequest(foreignApi, 'PUT', `${formPath}/${workspaceForm.id}/question-draft`, {
      data: { expectedVersionNo: workspaceDraft.revision, fields: beforeMove.questions.map(question => question.field) },
    });
    expect(deniedReorder.status()).toBe(404);
    const foreignPublication = await csrfAwareRequest(foreignApi, 'POST', `${formPath}/${eventForm.id}/versions`, {
      data: { action: 'publish', expectedVersionNo: 1, expectedDraftRevision: eventDraft.revision },
    });
    expect(foreignPublication.status()).toBe(404);
  } finally {
    await foreign.close();
  }

  const commonVersionId = await readPublication(page, eventForm.id, [{ label: 'Event common review', constraints: { minLength: 3 } }], eventDraft.revision, () =>
    page.getByTestId('aq-publish-common').click());

  const campaignsPath = `${core}/events/${eventId}/survey-campaigns`;
  const wrongParent = await csrfAwareRequest(page.request, 'POST', campaignsPath, {
    data: { formDefinitionId: eventForm.id, policyRef: randomUUID() },
  });
  expect(wrongParent.status()).toBe(400);
  await expect(page.getByTestId('aq-form-version').locator(`option[value="${commonVersionId}"]`)).toHaveCount(1);
  const campaign = observe(page, 'POST', campaignsPath);
  await page.getByRole('button', { name: 'このフォームでアンケートを作る', exact: true }).press('Enter');
  const linked = await readData<{ id: string; eventId: string; formDefinitionId: string }>(await campaign, 201);
  expect(linked).toMatchObject({ eventId, formDefinitionId: eventForm.id });

  const presentation = await csrfAwareRequest(page.request, 'POST', `${core}/events/${eventId}/presentations`, {
    data: { schedule: { title: `Synthetic presentation ${suffix}`,
      startAt: new Date().toISOString(), endAt: new Date(Date.now() + 60_000).toISOString() } },
  });
  expect(presentation.status()).toBe(201);
  const { data: createdPresentation } = await presentation.json();
  const targetsPath = `${core}/survey-campaigns/${linked.id}/targets`;
  const targetResponse = await csrfAwareRequest(page.request, 'POST', targetsPath, {
    data: { presentationId: createdPresentation.presentation.id, commonVersionId,
      settings: { enabled: true, resultsStopped: false } },
  });
  expect(targetResponse.status()).toBe(201);
  const { data: target } = await targetResponse.json();

  await page.reload();
  await page.getByTestId('aq-campaign').selectOption(linked.id);
  await page.getByTestId('aq-target').selectOption(target.id);
  await page.getByTestId('aq-edit-target-questions').press('Enter');
  await expect(page.locator('#aq-management-questions')).toBeFocused();
  await expect(page.getByText('発表の設問を読み込みました。', { exact: true })).toBeVisible();
  const questions = page.getByTestId('aq-question-drop-list');
  await expect(questions.locator('app-aq-common-question-row')).toHaveCount(0);
  await page.getByRole('textbox', { name: '質問文', exact: true }).fill('Presentation question');
  await page.getByRole('button', { name: '設問を追加', exact: true }).click();
  await editWithKeyboard(questions.locator('li'), 'Presentation supplemental review');

  const targetPath = `${core}/survey-targets/${target.id}`;
  const targetSave = observe(page, 'PUT', targetPath + '/question-draft');
  await page.getByTestId('aq-save-question-draft').press('Enter');
  const supplementalDraft = await readData<{ revision: number }>(await targetSave, 200);
  const supplementalPublish = observe(page, 'POST', targetPath + '/question-set-versions');
  await page.getByTestId('aq-publish-target').press('Enter');
  const supplementalResponse = await supplementalPublish;
  const supplementalVersion = await readData<{ id: string }>(supplementalResponse, 201);
  expect(supplementalResponse.request().postDataJSON()).toMatchObject({
    action: 'publish', expectedDraftRevision: supplementalDraft.revision,
  });
  const persisted = await page.request.get(targetPath + '/question-set-versions/' + supplementalVersion.id);
  expect(persisted.status()).toBe(200);
  const { data: savedSupplemental } = await persisted.json();
  expect(savedSupplemental.fields).toMatchObject([
    { label: 'Presentation supplemental review', constraints: { minLength: 3 } },
  ]);
});

test('authors and publishes all seven Workspace survey question types', async ({ page }) => {
  test.setTimeout(75_000);
  const workspaceId = encodeURIComponent(fixture('WORKSPACE_ID'));
  const title = `Synthetic Workspace types ${randomUUID()}`;
  await loginViaApi(page.request, credentials('SYNTHETIC'));
  await page.goto(`/app/workspaces/${workspaceId}/survey-forms`);
  await page.getByRole('textbox', { name: 'アンケート名', exact: true }).fill(title);
  const creating = observe(page, 'POST', formPath);
  await page.getByRole('button', { name: '下書きを作成', exact: true }).click();
  const { id } = await readData<{ id: string }>(await creating, 201);
  const openEditor = () => page.getByRole('button', { name: `下書きを編集 · ${title}`, exact: true }).click();
  await openEditor();

  const types = ['text', 'number', 'scale', 'date', 'boolean', 'singleChoice', 'multipleChoice'];
  const sections = page.locator('app-aq-workspace-draft-editor section.aq-management-section');
  for (const [index, type] of types.entries()) {
    await page.getByRole('combobox', { name: '設問の種類', exact: true }).selectOption(type);
    const addLabel = type === 'text' ? '自由記述の設問を追加' : '設問を追加';
    await page.getByRole('button', { name: addLabel, exact: true }).click();
    const row = sections.nth(index);
    await row.getByRole('textbox', { name: `設問 ${index + 1}`, exact: true }).fill(`Synthetic ${type}`);
    if (type === 'singleChoice' || type === 'multipleChoice') {
      await row.getByRole('textbox', { name: '選択肢 1', exact: true }).fill('First choice');
      await row.getByRole('button', { name: '選択肢を追加', exact: true }).click();
      await row.getByRole('textbox', { name: '選択肢 2', exact: true }).fill('Second choice');
    }
  }

  const draftPath = `${formPath}/${id}/question-draft`;
  const row = sections.last();
  await row.locator('summary').filter({ hasText: '翻訳（任意）' }).click();
  const translatedSave = observe(page, 'PUT', draftPath);
  await row.locator('[data-option-translation=ja]').nth(1).fill('二番目の選択肢');
  expect((await translatedSave).status()).toBe(200);
  const original = await readSavedWorkspaceDraft(page, id);
  const originalOptions = original.questions.at(-1)!.field.options!;
  const movedSave = observe(page, 'PUT', draftPath);
  await row.getByRole('button', { name: '設問 7 選択肢 2 上へ移動', exact: true }).press('Enter');
  expect((await movedSave).status()).toBe(200);
  await expect(row.getByRole('button', { name: '設問 7 選択肢 1 下へ移動', exact: true })).toBeFocused();
  const moved = await readSavedWorkspaceDraft(page, id);
  expect(moved.questions.at(-1)!.field.options).toEqual([originalOptions[1], originalOptions[0]]);

  const stale = await csrfAwareRequest(page.request, 'PUT', `${formPath}/${id}/question-draft`, {
    data: { expectedVersionNo: original.revision, fields: original.questions.map(question => question.field) },
  });
  expect(stale.status()).toBe(409);

  const undoSave = observe(page, 'PUT', draftPath);
  await page.getByRole('button', { name: '設問の編集を元に戻す', exact: true }).press('Enter');
  expect((await undoSave).status()).toBe(200);
  const undone = await readSavedWorkspaceDraft(page, id);
  expect(undone.questions.at(-1)!.field.options).toEqual(originalOptions);
  const redoSave = observe(page, 'PUT', draftPath);
  await page.getByRole('button', { name: '設問の編集をやり直す', exact: true }).press('Enter');
  expect((await redoSave).status()).toBe(200);
  const { revision, questions } = await readSavedWorkspaceDraft(page, id);
  expect(revision).toBeGreaterThan(undone.revision);
  expect(questions.at(-1)!.field.options).toEqual([originalOptions[1], originalOptions[0]]);
  await page.getByRole('button', { name: 'アンケート一覧に戻る', exact: true }).click();
  await openEditor();
  await expect(sections).toHaveCount(types.length);
  await expect(sections.last().getByRole('textbox', { name: '選択肢 2', exact: true })).toHaveValue('First choice');
  await expect(page.getByRole('button', { name: '設問の編集を元に戻す', exact: true })).toBeDisabled();

  await page.getByRole('button', { name: '初回公開を確認', exact: true }).click();
  const versionsPath = `${formPath}/${id}/versions`;
  const publishing = observe(page, 'POST', versionsPath);
  await page.getByRole('button', { name: '保存した設問を公開', exact: true }).click();
  const publication = await publishing;
  const version = await readData<{ id: string; versionNo: number }>(publication, 201);
  expect(publication.request().postDataJSON()).toMatchObject({ expectedDraftRevision: revision });
  expect(version.versionNo).toBe(1);

  const saved = await page.request.get(`${versionsPath}/${version.id}`);
  expect(saved.status()).toBe(200);
  const { data } = await saved.json();
  expect(data.fields).toMatchObject(types.map(type => ({
    label: `Synthetic ${type}`,
    type,
    ...(type === 'scale' ? { constraints: { minimum: 1, maximum: 5, step: 1 } } : {}),
    ...(type === 'singleChoice' || type === 'multipleChoice'
      ? { options: type === 'multipleChoice' ? [originalOptions[1], originalOptions[0]] : [{ label: 'First choice' }, { label: 'Second choice' }] } : {}),
  })));
});

test('creates independent Workspace drafts from the standard template version', async ({ page }) => {
  test.setTimeout(75_000);
  const workspaceId = encodeURIComponent(fixture('WORKSPACE_ID'));
  const suffix = randomUUID();
  const firstTitle = `Synthetic template first ${suffix}`;
  const secondTitle = `Synthetic template second ${suffix}`;
  const original = '発表で印象に残ったことは何ですか？';
  await loginViaApi(page.request, credentials('SYNTHETIC'));
  await page.goto(`/app/workspaces/${workspaceId}/survey-forms`);

  async function createDraft(title: string) {
    await page.getByRole('textbox', { name: 'アンケート名', exact: true }).fill(title);
    await page.getByRole('combobox', { name: 'フォームのテンプレート', exact: true })
      .selectOption('presentation-feedback-v1');
    const creating = observe(page, 'POST', formPath);
    await page.getByRole('button', { name: '下書きを作成', exact: true }).click();
    const response = await creating;
    expect(response.request().postDataJSON()).toMatchObject({
      owner: { scopeType: 'workspace', scopeId: workspaceId },
      standardTemplateVersion: 'presentation-feedback-v1',
    });
    return readData<{ id: string }>(response, 201);
  }

  const first = await createDraft(firstTitle);
  const second = await createDraft(secondTitle);
  expect(first.id).not.toBe(second.id);
  const openEditor = (title: string) => page.getByRole('button', { name: `下書きを編集 · ${title}`, exact: true }).click();
  await openEditor(firstTitle);
  const firstQuestion = page.getByRole('textbox', { name: '設問 1', exact: true });
  await expect(firstQuestion).toHaveValue(original);
  await firstQuestion.fill('Synthetic customized question');
  const saved = await readSavedWorkspaceDraft(page, first.id);
  expect(saved.questions[0].field.label).toBe('Synthetic customized question');

  await page.getByRole('button', { name: 'アンケート一覧に戻る', exact: true }).click();
  await openEditor(secondTitle);
  await expect(firstQuestion).toHaveValue(original);
  await expect(page.getByRole('textbox', { name: '設問 2', exact: true })).toHaveValue('発表への提案があればお書きください。');
});
