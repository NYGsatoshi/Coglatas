import type { AppLocale } from '../../core/i18n/i18n.service';

const JAPANESE = {
  language: '表示言語',
  program: '発表一覧',
  programError: '発表一覧を読み込めませんでした。',
  programEmpty: '公開中の発表はありません。',
  programEntry: 'この発表のアンケートに回答',
  survey: '発表アンケート',
  surveyError: 'アンケートを読み込めませんでした。QRコードまたはリンクを確認してください。',
  loading: '読み込み中…',
  more: 'さらに表示',
  retryLoad: '再読み込み',
  required: '必須',
  answeredQuestions: '入力済みの設問',
  anonymousMode: '匿名で回答',
  optionalNameMode: '名前の入力は任意',
  requiredNameMode: '名前の入力が必要',
  name: 'お名前',
  consent: 'ログイン中のアカウントと回答を関連付けることに同意します。',
  anonymousNotice: '回答は、閲覧権限のある発表者や審査員などに表示されます。自由記述には個人情報を書かないでください。',
  namedNotice: '回答は、閲覧権限のある発表者や審査員などに表示されます。入力した氏名や連携したアカウントの情報は、本人情報の閲覧権限を持つ担当者にのみ表示されます。自由記述には個人情報を書かないでください。',
  submit: '送信',
  submitting: '送信中…',
  accepted: '視聴者向けフォームの回答を受け付けました',
  alreadyAccepted: 'このブラウザーでは、このアンケートの回答を送信済みです。',
  closed: '現在、このアンケートは回答を受け付けていません。',
  invalid: '必須項目や入力内容を確認してください。',
  rejected: '回答を受け付けられませんでした。受付状況や入力内容を確認してください。',
  pending: '回答が受理されたか確認できません。同じ回答のまま送信を再試行できます。',
  expired: '回答結果を確認できる期間が終了しました。受付済みの可能性があります。',
  retrySubmit: '同じ回答を再試行',
  yes: 'はい',
  no: 'いいえ',
} as const;

type AudienceCopy = { readonly [Key in keyof typeof JAPANESE]: string };

const ENGLISH: AudienceCopy = {
  language: 'Display language',
  program: 'Presentations',
  programError: 'Could not load the presentation list.',
  programEmpty: 'No presentations are currently published.',
  programEntry: 'Answer this presentation survey',
  survey: 'Presentation survey',
  surveyError: 'Could not load the survey. Check the QR code or link.',
  loading: 'Loading…',
  more: 'Show more',
  retryLoad: 'Reload',
  required: 'Required',
  answeredQuestions: 'Questions answered',
  anonymousMode: 'Answer anonymously',
  optionalNameMode: 'Name is optional',
  requiredNameMode: 'Name is required',
  name: 'Your name',
  consent: 'I agree to link my answers to my signed-in account.',
  anonymousNotice: 'Authorized presenters, judges, and others with access can see your answers. Keep personal information out of written responses.',
  namedNotice: 'Authorized presenters, judges, and others with access can see your answers. Only authorized staff with access to respondent identities can see the name you enter or information about your linked account. Keep personal information out of written responses.',
  submit: 'Submit',
  submitting: 'Submitting…',
  accepted: 'Your survey response was received.',
  alreadyAccepted: 'This browser has already submitted a response to this survey.',
  closed: 'This survey is currently closed.',
  invalid: 'Check the required fields and your answers.',
  rejected: 'Your response could not be accepted. Check the survey status and your answers.',
  pending: 'We could not confirm receipt. You can retry with the same answers.',
  expired: 'The confirmation window has ended. Your response may have been received.',
  retrySubmit: 'Retry with the same answers',
  yes: 'Yes',
  no: 'No',
};

export const AQ_PUBLIC_COPY: Record<AppLocale, AudienceCopy> = { ja: JAPANESE, en: ENGLISH };

/** Translate the two legacy platform notices and retain any other published notice text. */
export function localizePublicNotice(notice: string, locale: AppLocale): string {
  const copy = AQ_PUBLIC_COPY[locale];
  if (notice === JAPANESE.anonymousNotice) return copy.anonymousNotice;
  if (notice === JAPANESE.namedNotice) return copy.namedNotice;
  return notice;
}
