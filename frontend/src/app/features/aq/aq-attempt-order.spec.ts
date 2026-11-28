import { orderSurveyShuffleGroup, SurveyShuffleGroupKind } from './aq-attempt-order';
import vectors from './aq-attempt-order.vectors.json';

describe('Published survey attempt order', () => {
  it.each(vectors)('matches the shared vector for $name', async vector => {
    const slots = Object.freeze(vector.slots);
    const first = await orderSurveyShuffleGroup(vector.version, vector.seed, vector.kind as SurveyShuffleGroupKind, vector.groupKey, slots);
    const replay = await orderSurveyShuffleGroup(vector.version, vector.seed, vector.kind as SurveyShuffleGroupKind, vector.groupKey, slots);

    expect(first.map(slot => slot.key)).toEqual(vector.expected);
    expect(replay).toEqual(first);
  });

  it('rejects unsupported algorithm versions and groups', async () => {
    await expect(orderSurveyShuffleGroup(2, 'seed', 'questions', 'group', []))
      .rejects.toThrow('algorithm version');
    await expect(orderSurveyShuffleGroup(1, 'seed', 'invalid' as SurveyShuffleGroupKind, 'group', []))
      .rejects.toThrow('group kind');
  });

  it('rejects duplicate keys and fields that cannot be encoded unambiguously', async () => {
    await expect(orderSurveyShuffleGroup(1, 'seed', 'questions', 'group', [{ key: 'a' }, { key: 'a' }]))
      .rejects.toThrow('distinct keys');
    await expect(orderSurveyShuffleGroup(1, 'invalid\0seed', 'questions', 'group', []))
      .rejects.toThrow('NUL separators');
    await expect(orderSurveyShuffleGroup(1, 'seed', 'questions', 'group', [{ key: '\uD800' }]))
      .rejects.toThrow('Unicode');
  });
});
