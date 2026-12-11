import { ComponentFixture, TestBed } from '@angular/core/testing';

import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { testGameState } from '@domain/testing/test-game-state';
import { ValidationSeverity } from 'vanilla-jsoneditor';
import { GameStateStore } from '../store/game-state.store';
import { DebugPanelComponent } from './debug-panel.component';

describe('DebugPanelComponent', () => {
  let component: DebugPanelComponent;
  let fixture: ComponentFixture<DebugPanelComponent>;
  let mockGameStateService: InstanceType<typeof GameStateStore>;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [DebugPanelComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();

    mockGameStateService = TestBed.inject(GameStateStore);
    fixture = TestBed.createComponent(DebugPanelComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
  });

  it('should create', () => {
    expect(component).toBeTruthy();
  });

  it('should report the path and message for an invalid map connection', () => {
    const invalidState = {
      ...testGameState,
      scenarioMap: {
        ...testGameState.scenarioMap,
        connections: testGameState.scenarioMap.connections.map(({ to }) => ({ from: to, to })),
      },
    };

    expect(component.validateState(invalidState)).toEqual([
      {
        path: ['scenarioMap', 'connections', '0'],
        message: 'Illegal connection to the same location',
        severity: ValidationSeverity.error,
      },
    ]);
  });

  it('should update game state', () => {
    component.gameState.set(testGameState);
    component.updateGameState();

    expect(component.stateErrors).toBe('');
    expect(mockGameStateService.gameState()).toEqual(testGameState);
  });
});
