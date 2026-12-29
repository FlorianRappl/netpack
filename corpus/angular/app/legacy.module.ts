import { CommonModule } from '@angular/common';
import { Component, NgModule, QueryList, ViewChildren, ElementRef } from '@angular/core';
import { RouterModule } from '@angular/router';

@Component({
  selector: 'app-legacy',
  standalone: false,
  template: `
    <ul>
      <li #item *ngFor="let item of items; let i = index">{{ i }}: {{ item | uppercase }}</li>
    </ul>
    <button (click)="count()">{{ total }}</button>
  `,
})
export class LegacyComponent {
  @ViewChildren('item') rows!: QueryList<ElementRef>;
  items = ['a', 'b'];
  total = 0;

  count() {
    this.total = this.rows.length;
  }
}

@NgModule({
  declarations: [LegacyComponent],
  imports: [CommonModule, RouterModule.forChild([{ path: '', component: LegacyComponent }])],
})
export class LegacyModule {}
