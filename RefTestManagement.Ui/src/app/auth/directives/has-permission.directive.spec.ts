import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { PermissionsService } from '../services/permissions';
import { HasPermission } from './has-permission.directive';

@Component({
  imports: [HasPermission],
  template: `<button *hasPermission="required()">Create</button>`,
})
class Host {
  readonly required = signal('ref-tests:create');
}

describe('HasPermission', () => {
  let granted: ReturnType<typeof signal<string[]>>;

  beforeEach(() => {
    granted = signal<string[]>([]);
    TestBed.configureTestingModule({
      imports: [Host],
      providers: [
        {
          provide: PermissionsService,
          useValue: { hasPermission: (p: string) => granted().includes(p) },
        },
      ],
    });
  });

  afterEach(() => TestBed.resetTestingModule());

  function render() {
    const fixture = TestBed.createComponent(Host);
    fixture.detectChanges();
    return fixture;
  }

  const button = (el: HTMLElement) => el.querySelector('button');

  it('renders content when the permission is held', () => {
    granted.set(['ref-tests:create']);
    const fixture = render();
    expect(button(fixture.nativeElement)?.textContent).toContain('Create');
  });

  it('hides content when the permission is missing', () => {
    const fixture = render();
    expect(button(fixture.nativeElement)).toBeNull();
  });

  it('reacts when permissions are granted and revoked', () => {
    const fixture = render();
    granted.set(['ref-tests:create']);
    fixture.detectChanges();
    expect(button(fixture.nativeElement)).not.toBeNull();

    granted.set([]);
    fixture.detectChanges();
    expect(button(fixture.nativeElement)).toBeNull();
  });

  it('reacts when the required permission input changes', () => {
    granted.set(['ref-tests:create']);
    const fixture = render();
    fixture.componentInstance.required.set('ref-tests:delete');
    fixture.detectChanges();
    expect(button(fixture.nativeElement)).toBeNull();
  });
});
