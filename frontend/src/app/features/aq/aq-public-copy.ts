import type { AppLocale } from '../../core/i18n/i18n.service';
import type { ReceptionReason } from './aq-api';

const MESSAGES = {
  language: ['表示言語', 'Display language'],
  program: ['発表一覧', 'Presentations'],
  programError: ['発表一覧を読み込めませんでした。', 'Could not load the presentation list.'],
  programEmpty: ['公開中の発表はありません。', 'No presentations are currently published.'],
  noProgramMatches: ['条件に一致する発表はありません。', 'No presentations match these filters.'],
  filterTitle: ['発表タイトル', 'Presentation title'],
  filterVenue: ['会場', 'Venue'],
  filterFrom: ['開始時刻の下限（端末の時刻）', 'Starts at or after (device time)'],
  filterUntil: ['開始時刻の上限（端末の時刻）', 'Starts before (device time)'],
  applyFilters: ['絞り込む', 'Apply filters'],
  clearFilters: ['絞り込みを解除', 'Clear filters'],
  invalidProgramTime: ['終了時刻は開始時刻より後にしてください。', 'Enter an end time later than the start time.'],
  programEntry: ['この発表のアンケートに回答', 'Answer this presentation survey'],
  survey: ['発表アンケート', 'Presentation survey'],
  surveyError: ['アンケートを読み込めませんでした。QRコードまたはリンクを確認してください。', 'Could not load the survey. Check the QR code or link.'],
  loading: ['読み込み中…', 'Loading…'],
  more: ['さらに表示', 'Show more'],
  retryLoad: ['再読み込み', 'Reload'],
  required: ['必須', 'Required'],
  answeredQuestions: ['入力済みの設問', 'Questions answered'],
  anonymousMode: ['匿名で回答', 'Answer anonymously'],
  optionalNameMode: ['名前の入力は任意', 'Name is optional'],
  requiredNameMode: ['名前の入力が必要', 'Name is required'],
  name: ['お名前', 'Your name'],
  consent: ['ログイン中のアカウントと回答を関連付けることに同意します。', 'I agree to link my answers to my signed-in account.'],
  anonymousNotice: [
    '回答は、閲覧権限のある発表者や審査員などに表示されます。自由記述には個人情報を書かないでください。',
    'Authorized presenters, judges, and others with access can see your answers. Keep personal information out of written responses.',
  ],
  namedNotice: [
    '回答は、閲覧権限のある発表者や審査員などに表示されます。入力した氏名や連携したアカウントの情報は、本人情報の閲覧権限を持つ担当者にのみ表示されます。自由記述には個人情報を書かないでください。',
    'Authorized presenters, judges, and others with access can see your answers. Only authorized staff with access to respondent identities can see the name you enter or information about your linked account. Keep personal information out of written responses.',
  ],
  submit: ['送信', 'Submit'],
  submitting: ['送信中…', 'Submitting…'],
  accepted: ['視聴者向けフォームの回答を受け付けました', 'Your survey response was received.'],
  alreadyAccepted: ['このブラウザーでは、このアンケートの回答を送信済みです。', 'This browser has already submitted a response to this survey.'],
  closed: ['現在、このアンケートは回答を受け付けていません。', 'This survey is currently closed.'],
  responseCapacityExhausted: ['回答数が上限に達したため、このアンケートの受付は終了しました。', 'This survey has reached its response limit.'],
  notStarted: ['このアンケートの受付はまだ始まっていません。', 'This survey is not open yet.'],
  windowExpired: ['このアンケートの受付期間は終了しました。', 'The response period for this survey has ended.'],
  manualStop: ['このアンケートの受付は停止中です。', 'Responses to this survey are paused.'],
  deactivated: ['このアンケートは現在公開受付を行っていません。', 'This survey is currently unavailable.'],
  review: ['回答を確認', 'Review answers'],
  editResponse: ['回答を編集', 'Edit answers'],
  confirmSubmission: ['この内容で送信', 'Submit these answers'],
  checkingReception: ['受付状況を確認中…', 'Checking whether the survey is open…'],
  confirmationUnavailable: ['受付状況を確認できませんでした。接続を確認して、もう一度お試しください。', 'Could not check whether the survey is open. Check your connection and try again.'],
  formChanged: ['アンケートが更新されました。新しい内容を確認してから回答してください。', 'This survey has changed. Review the updated form before answering.'],
  linkedAccount: ['ログイン中のアカウントと関連付ける', 'Link to signed-in account'],
  unavailableOption: ['選択肢を確認できません', 'Choice unavailable'],
  invalid: ['必須項目や入力内容を確認してください。', 'Check the required fields and your answers.'],
  rejected: [
    '回答を受け付けられませんでした。受付状況や入力内容を確認してください。',
    'Your response could not be accepted. Check the survey status and your answers.',
  ],
  pending: ['回答が受理されたか確認できません。同じ回答のまま送信を再試行できます。', 'We could not confirm receipt. You can retry with the same answers.'],
  expired: ['回答結果を確認できる期間が終了しました。受付済みの可能性があります。', 'The confirmation window has ended. Your response may have been received.'],
  retrySubmit: ['同じ回答を再試行', 'Retry with the same answers'],
  replacementLink: ['新しい回答用リンク', 'Replacement survey link'],
  retryReplacement: ['新しいリンクで再試行', 'Retry using the replacement link'],
  replacementUnavailable: ['このリンクを確認できません。共有された新しい回答用リンクを入力してください。', 'We could not verify this link. Enter the replacement survey link you were given.'],
  replacementMismatch: ['別のフォームのリンクです。元の回答が受理されたかは確認できません。', 'This link is for a different form. We could not confirm whether the original response was received.'],
  yes: ['はい', 'Yes'],
  no: ['いいえ', 'No'],
} as const satisfies Readonly<Record<string, readonly [japanese: string, english: string]>>;

export const RECEPTION_REASONS = {
  responseCapacityExhausted: true,
  notStarted: true,
  windowExpired: true,
  manualStop: true,
  deactivated: true,
} as const satisfies Readonly<Record<ReceptionReason, true>>;

type AudienceCopy = Readonly<Record<keyof typeof MESSAGES, string>>;

function messagesFor(locale: AppLocale): AudienceCopy {
  const index = locale === 'ja' ? 0 : 1;
  return Object.fromEntries(Object.entries(MESSAGES).map(([key, translations]) =>
    [key, translations[index]])) as AudienceCopy;
}

export const AQ_PUBLIC_COPY: Readonly<Record<AppLocale, AudienceCopy>> = {
  ja: messagesFor('ja'),
  en: messagesFor('en'),
};

/** Translate the two legacy platform notices and retain any other published notice text. */
export function localizePublicNotice(notice: string, locale: AppLocale): string {
  const copy = AQ_PUBLIC_COPY[locale];
  if (notice === AQ_PUBLIC_COPY.ja.anonymousNotice) return copy.anonymousNotice;
  if (notice === AQ_PUBLIC_COPY.ja.namedNotice) return copy.namedNotice;
  return notice;
}
