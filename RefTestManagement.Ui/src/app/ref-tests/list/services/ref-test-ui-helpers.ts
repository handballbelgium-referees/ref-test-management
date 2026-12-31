import { Service } from '@angular/core';
import { RefTestStatus } from '../../../../../graphql/generated';

/**
 * Service providing UI utility methods for ref test display,
 * such as status class mapping and formatting helpers.
 */
@Service()
export class RefTestUIHelpers {
  /**
   * Get the CSS class for a ref test status badge
   */
  getStatusClass(status: RefTestStatus): string {
    const statusClasses: Record<RefTestStatus, string> = {
      PENDING: 'bg-yellow-100 text-yellow-800',
      IN_PROGRESS: 'bg-blue-100 text-blue-800',
      COMPLETED: 'bg-success-100 text-success-800',
      EXPIRED: 'bg-red-100 text-red-800',
      PENDING_APPROVAL: 'bg-orange-100 text-orange-800',
      REJECTED: 'bg-error-100 text-error-800',
    };

    return statusClasses[status] ?? 'bg-neutral-100 text-neutral-800';
  }

  /**
   * Get the display label for a status
   */
  getStatusLabel(status: RefTestStatus): string {
    const labels: Record<RefTestStatus, string> = {
      PENDING: 'Pending',
      IN_PROGRESS: 'In Progress',
      COMPLETED: 'Completed',
      EXPIRED: 'Expired',
      PENDING_APPROVAL: 'Pending Approval',
      REJECTED: 'Rejected',
    };

    return labels[status] ?? 'Unknown';
  }

  /**
   * Format time in minutes to a readable string
   */
  formatTimeInMinutes(minutes: number): string {
    if (minutes < 60) {
      return `${minutes} min`;
    }

    const hours = Math.floor(minutes / 60);
    const remainingMinutes = minutes % 60;

    if (remainingMinutes === 0) {
      return `${hours} hr`;
    }

    return `${hours} hr ${remainingMinutes} min`;
  }
}
