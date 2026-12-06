using Microsoft.EntityFrameworkCore;
using RobotMissionMS.DataAccess.Entities;

namespace RobotMissionMS.DataAccess.Persistence;

/// <summary>Mapping for migrations 017-020, 024 and 025. Expression and filtered indexes of 018 exist only in SQL.</summary>
internal static class FrontendAlignmentModelBuilderExtensions
{
    public static void ConfigureFrontendAlignment(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RobotType>().Property(x => x.PayloadUnit).HasMaxLength(5).HasDefaultValueSql("'kg'::character varying");
        modelBuilder.Entity<RobotType>().Property(x => x.HomeLabel).HasMaxLength(40);
        modelBuilder.Entity<Item>().Property(x => x.CapacityLimitNote).HasMaxLength(100);
        modelBuilder.Entity<MissionType>(entity =>
        {
            entity.Property(x => x.Description).HasMaxLength(500);
            // 0 is a real value for scheduled types: do not let the database default (10 / 180) replace it.
            entity.Property(x => x.DepartDelaySec).HasSentinel(-1);
            entity.Property(x => x.WaitTimeoutSec).HasSentinel(-1);
        });
        modelBuilder.Entity<RobotType>().Property(x => x.SortOrder).HasDefaultValue(1000).HasSentinel(1000);
        modelBuilder.Entity<Item>().Property(x => x.SortOrder).HasDefaultValue(1000).HasSentinel(1000);
        modelBuilder.Entity<MissionType>().Property(x => x.SortOrder).HasDefaultValue(1000).HasSentinel(1000);
        modelBuilder.Entity<Location>().Property(x => x.SortOrder).HasDefaultValue(1000).HasSentinel(1000);
        modelBuilder.Entity<BatchRow>(entity =>
        {
            entity.Property(x => x.QuantityText).HasMaxLength(50);
            entity.Property(x => x.PriorityText).HasMaxLength(50);
        });
        modelBuilder.Entity<Batch>(entity =>
        {
            entity.HasIndex(x => x.HospitalFileId, "Batches_HospitalFileId_idx");
            entity.HasOne(x => x.HospitalFile).WithMany().HasForeignKey(x => x.HospitalFileId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("Batches_HospitalFileId_fkey");
        });
        modelBuilder.Entity<Robot>().Property(x => x.Note).HasMaxLength(500);
        modelBuilder.Entity<User>().Property(x => x.IsFixed).HasDefaultValue(false);
        modelBuilder.Entity<ActivityLog>(entity =>
        {
            entity.Property(x => x.EventKind).HasMaxLength(30);
            entity.Property(x => x.DisplayText).HasMaxLength(1000);
            entity.HasIndex(x => new { x.ZoneId, x.Timestamp }, "ActivityLogs_ZoneId_Timestamp_idx").IsDescending(false, true);
            entity.HasOne(x => x.Zone).WithMany().HasForeignKey(x => x.ZoneId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("ActivityLogs_ZoneId_fkey");
        });
        modelBuilder.Entity<Trip>(entity =>
        {
            entity.Property(x => x.Kind).HasColumnType("trip_kind").HasDefaultValueSql("'DELIVERY'::trip_kind");
            entity.Property(x => x.TripCode).HasDefaultValueSql("('CH-' || nextval('public.\"TripCode_seq\"'))");
            entity.HasIndex(x => x.PlanId, "Trips_PlanId_idx");
            entity.HasOne(x => x.Plan).WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("Trips_PlanId_fkey");
        });
        modelBuilder.Entity<Mission>(entity =>
        {
            entity.Property(x => x.PartNo).HasDefaultValue(1).HasSentinel(1);
            entity.Property(x => x.PartCount).HasDefaultValue(1).HasSentinel(1);
            entity.Property(x => x.FailCount).HasDefaultValue(0);
            entity.Property(x => x.Version).HasDefaultValue(1L).HasSentinel(1L).IsConcurrencyToken();
        });
        modelBuilder.Entity<DispatchPlan>(entity =>
        {
            entity.Property(x => x.PlanCode).HasMaxLength(20).HasDefaultValueSql("('L-' || nextval('public.\"PlanCode_seq\"'))");
            entity.HasIndex(x => x.PlanCode, "DispatchPlans_PlanCode_key").IsUnique();
            entity.Property(x => x.Score).HasPrecision(14, 4);
            entity.Property(x => x.BaselineScore).HasPrecision(14, 4);
            entity.Property(x => x.LateMinutes).HasPrecision(10, 2);
            entity.Property(x => x.BaselineLateMinutes).HasPrecision(10, 2);
            entity.Property(x => x.CandidateRobotIds).HasDefaultValueSql("'{}'::uuid[]");
        });
        modelBuilder.Entity<DispatchPlanTask>().Property(x => x.Explanation).HasMaxLength(1000);
        modelBuilder.Entity<Alert>(entity =>
        {
            entity.Property(x => x.AlertCode).HasMaxLength(20).HasDefaultValueSql("('SC-' || nextval('public.\"AlertCode_seq\"'))");
            entity.HasIndex(x => x.AlertCode, "Alerts_AlertCode_key").IsUnique();
            entity.Property(x => x.AssignedToName).HasMaxLength(200);
            entity.Property(x => x.Version).HasDefaultValue(1L).HasSentinel(1L).IsConcurrencyToken();
            entity.HasOne(x => x.AssignedToUser).WithMany().HasForeignKey(x => x.AssignedToUserId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("Alerts_AssignedToUserId_fkey");
            entity.HasOne(x => x.ReplacementRobot).WithMany().HasForeignKey(x => x.ReplacementRobotId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("Alerts_ReplacementRobotId_fkey");
        });
        modelBuilder.Entity<MissionSchedule>(entity =>
        {
            entity.Property(x => x.ScheduleCode).HasMaxLength(20).HasDefaultValueSql("('LD-' || nextval('public.\"ScheduleCode_seq\"'))");
            entity.HasIndex(x => x.ScheduleCode, "MissionSchedules_ScheduleCode_key").IsUnique();
        });
        modelBuilder.Entity<HospitalFile>(entity =>
        {
            entity.Property(x => x.FileCode).HasMaxLength(20).HasDefaultValueSql("('FILE-' || nextval('public.\"HospitalFileCode_seq\"'))");
            entity.HasIndex(x => x.FileCode, "HospitalFiles_FileCode_key").IsUnique();
        });
        modelBuilder.Entity<RobotCompartment>(entity =>
        {
            entity.ToTable("RobotCompartments");
            entity.HasKey(x => new { x.RobotId, x.SlotNo }).HasName("RobotCompartments_pkey");
            entity.Property(x => x.SlotNo).ValueGeneratedNever();
            entity.Property(x => x.State).HasColumnType("compartment_state").HasDefaultValueSql("'EMPTY'::compartment_state");
            entity.Property(x => x.WeightKg).HasPrecision(10, 3);
            entity.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(x => x.MissionId, "RobotCompartments_MissionId_idx");
            entity.HasOne(x => x.Robot).WithMany().HasForeignKey(x => x.RobotId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("RobotCompartments_RobotId_fkey");
            entity.HasOne(x => x.Mission).WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("RobotCompartments_MissionId_fkey");
            entity.HasOne(x => x.Trip).WithMany().HasForeignKey(x => x.TripId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("RobotCompartments_TripId_fkey");
        });
        modelBuilder.Entity<MissionDeliveryAttempt>(entity =>
        {
            entity.ToTable("MissionDeliveryAttempts");
            entity.HasKey(x => x.Id).HasName("MissionDeliveryAttempts_pkey");
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.ConfirmMode).HasMaxLength(20);
            entity.Property(x => x.FailNote).HasMaxLength(500);
            entity.Property(x => x.WeightKg).HasPrecision(10, 3);
            entity.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(x => new { x.MissionId, x.AttemptNo }, "MissionDeliveryAttempts_MissionId_AttemptNo_key").IsUnique();
            entity.HasOne(x => x.Mission).WithMany(x => x.DeliveryAttempts).HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("MissionDeliveryAttempts_MissionId_fkey");
            entity.HasOne(x => x.Trip).WithMany().HasForeignKey(x => x.TripId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("MissionDeliveryAttempts_TripId_fkey");
            entity.HasOne(x => x.Robot).WithMany().HasForeignKey(x => x.RobotId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("MissionDeliveryAttempts_RobotId_fkey");
        });
    }
}
