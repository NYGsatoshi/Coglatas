const ja = {
  title: 'フィードバックの出力',
  prepareAggregate: '集計を準備',
  prepareDetail: '詳細を準備',
  saveCsv: 'CSVを確認・保存',
  saveJson: 'JSONを確認・保存',
  saveXlsx: 'XLSXを確認・保存',
  savePdf: 'PDFを確認・保存',
  actionFailed: '操作を完了できませんでした。',
  status: {
    requested: '出力を要求しました。',
    checked: '出力状態を確認しました。',
    preparing: '出力を準備中です。',
    unavailable: 'この出力を保存できません。',
    saveReady: '保存の準備ができました。',
    saved: '出力を保存しました。',
  },
};

const en: typeof ja = {
  title: 'Export feedback',
  prepareAggregate: 'Prepare summary export',
  prepareDetail: 'Prepare detailed export',
  saveCsv: 'Check and save CSV',
  saveJson: 'Check and save JSON',
  saveXlsx: 'Check and save XLSX',
  savePdf: 'Check and save PDF',
  actionFailed: 'Could not complete the action.',
  status: {
    requested: 'Export requested.',
    checked: 'Export status checked.',
    preparing: 'Preparing the export.',
    unavailable: 'This export is unavailable.',
    saveReady: 'The export is ready to save.',
    saved: 'Export saved.',
  },
};

export type AqFeedbackExportStatus = keyof typeof ja.status;
export const AQ_FEEDBACK_EXPORT_COPY = { ja, en };
