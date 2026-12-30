using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

public interface IExamSessionRetryMatcher
{
    string Protect(ExamSessionEntry entry, RefTestParticipant participant);
    bool Matches(ExamSessionEntry entry, RefTestParticipant participant, DateTime now);
}
