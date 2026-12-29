import { Component, ElementRef, inject, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MarkedDirective, NamesPipe } from './shared';
import { TaskComponent } from './task.component';
import { TaskService } from './task.service';

@Component({
  selector: 'app-home',
  imports: [FormsModule, MarkedDirective, NamesPipe, TaskComponent],
  templateUrl: './home.component.html',
})
export class HomeComponent {
  protected readonly service = inject(TaskService);
  protected readonly field = viewChild.required<ElementRef<HTMLInputElement>>('field');
  protected name = '';

  add() {
    this.service.add(this.name);
    this.name = '';
    this.field().nativeElement.dataset['added'] = 'yes';
  }
}
