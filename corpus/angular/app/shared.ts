import { AfterViewInit, Directive, ElementRef, Optional, Pipe, PipeTransform, Renderer2, model } from '@angular/core';
import type { Task } from './task.service';

@Pipe({ name: 'names' })
export class NamesPipe implements PipeTransform {
  transform(tasks: readonly Task[], separator = ', ') {
    return tasks.map((m) => m.name).join(separator);
  }
}

@Directive()
export abstract class Marker implements AfterViewInit {
  protected constructor(protected readonly element: ElementRef<HTMLElement>, @Optional() protected readonly renderer: Renderer2 | null) {}

  abstract ngAfterViewInit(): void;
}

@Directive({ selector: '[appMarked]' })
export class MarkedDirective extends Marker {
  readonly appMarked = model('');

  constructor(element: ElementRef<HTMLElement>, renderer: Renderer2) {
    super(element, renderer);
  }

  ngAfterViewInit() {
    this.renderer?.setAttribute(this.element.nativeElement, 'data-marked', this.appMarked());
  }
}
