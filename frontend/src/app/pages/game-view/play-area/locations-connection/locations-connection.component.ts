import { ChangeDetectionStrategy, Component, computed, DOCUMENT, inject, input } from '@angular/core';
import { GameMap } from '@domain/game-map.model';
import { ConnectionPointsService } from './connection-points.service';

@Component({
  selector: 'ah-locations-connection',
  imports: [],
  templateUrl: './locations-connection.component.html',
  styles: ``,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class LocationsConnectionComponent {
  private readonly connectionsService = inject(ConnectionPointsService);
  private readonly document = inject(DOCUMENT);

  public readonly map = input.required<GameMap>();
  public readonly from = input.required<string>();
  public readonly to = input.required<string>();
  public readonly fromColor = input<string | undefined>('var(--color-stone-700)');
  public readonly toColor = input<string | undefined>('var(--color-stone-700)');

  private readonly options = {
    horizontalStep: 0.25,
    verticalStep: 0.33,
    borderOffset: 12,
  };

  protected readonly connection = computed(() => {
    const hasLocation = this.map().places.some(p => p.location === this.from() || p.location === this.to());

    if (!hasLocation) {
      console.debug(`No location found for location ${this.from()} or ${this.to()}`);
    }

    const startElement = this.document.querySelector(this.from());
    const endElement = this.document.querySelector(this.to());

    if (!(startElement instanceof HTMLElement)) {
      throw new TypeError('Could not find element by selector ' + this.from());
    }

    if (!(endElement instanceof HTMLElement)) {
      throw new TypeError('Could not find element by selector ' + this.to());
    }

    const [from, to] = this.connectionsService.getConnectors(startElement, endElement);

    return {
      from: this.connectionsService.getPoint(startElement, from, this.options),
      to: this.connectionsService.getPoint(endElement, to, this.options),
    };
  });

  protected readonly gradientName = computed(() => `gradient-${this.sanitize(this.fromColor())}-${this.sanitize(this.toColor())}`);

  protected readonly markerStartName = computed(() => `arrow-${this.sanitize(this.fromColor())}`);
  protected readonly markerEndName = computed(() => `arrow-${this.sanitize(this.toColor())}`);

  private sanitize(str: string | undefined): string {
    return str?.replace('(', '_').replace(')', '_') ?? '';
  }
}
