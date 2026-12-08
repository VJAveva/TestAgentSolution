import { describe, it, expect } from 'vitest';
import { isFeatureOn } from './featureStore';

describe('featureStore', () => {
  it('Should_TreatMissingKeysAsOn_When_TheFeatureIsOnByDefault', () => {
    expect(isFeatureOn({}, 'PipelineBuilder')).toBe(true);
    expect(isFeatureOn({ PipelineBuilder: false }, 'PipelineBuilder')).toBe(false);
  });

  it('Should_TreatAMissingPipelineAssistantAsOff_Until_TheServerTurnsItOn', () => {
    expect(isFeatureOn({}, 'PipelineAssistant')).toBe(false);
    expect(isFeatureOn({ PipelineAssistant: true }, 'PipelineAssistant')).toBe(true);
  });
});
