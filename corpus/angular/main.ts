import { bootstrapApplication } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { AppComponent } from './app/app.component';
import { APP_CONFIG } from './app/config';
import { HomeComponent } from './app/home.component';

bootstrapApplication(AppComponent, {
  providers: [
    { provide: APP_CONFIG, useValue: { title: 'Tasks' } },
    provideRouter([
      { path: '', component: HomeComponent },
      { path: 'details/:id', loadComponent: () => import('./app/details.component').then((m) => m.DetailsComponent) },
      { path: 'legacy', loadChildren: () => import('./app/legacy.module').then((m) => m.LegacyModule) },
    ]),
  ],
}).catch((err) => console.error(err));
