# Run ONLY in the isolated Redmine image. Only STEP9, STEP12 and STEP16 permit application writes.
require 'securerandom'
db = ActiveRecord::Base.connection_db_config
competition = %w[compete rush].include?(ARGV.fetch(0))
write = ARGV.fetch(0) == 'write'
wbs = ARGV.fetch(0) == 'wbs'
calibrate = ARGV.fetch(0) == 'calibrate'
risk = ARGV.fetch(0) == 'risk'
ranking = ARGV.fetch(0) == 'ranking'
portfolio = ARGV.fetch(0) == 'portfolio'
mode = if portfolio then 'STEP16'
       elsif ranking then 'STEP15'
       elsif risk then 'STEP14'
       elsif calibrate then 'STEP13'
       elsif wbs then 'STEP12'
       elsif write then 'STEP9'
       elsif competition then 'STEP7'
       else 'STEP6'
       end
abort 'Not the pilot database' unless ENV['REPLAN_PILOT'] == mode &&
  db.adapter == 'sqlite3' && File.expand_path(db.database) == Rails.root.join('sqlite/redmine.db').to_s
ActionMailer::Base.perform_deliveries = false
I18n.locale = :ja
admin = User.find_by!(login: 'admin')
User.current = admin
projects = %w[pilot-a pilot-b pilot-c]
day = Date.new(2026, 12, 7)
def record_time(issue, date, hours, project_only: false)
  TimeEntry.create!(project: issue.project, issue: project_only ? nil : issue,
                    user: issue.assigned_to, author: User.current, spent_on: date, hours: hours,
                    activity: TimeEntryActivity.active.first!)
end

def close_at(issue, date)
  # Adding a relation or recording time can advance the issue's lock version.
  issue.reload.update!(status: IssueStatus.where(is_closed: true).order(:position).first!, done_ratio: 100)
  # Reproduce elapsed days without changing the system clock of Redmine or the host.
  stamp = Time.new(date.year, date.month, date.day, 16, 0, 0, '+09:00')
  issue.update_columns(closed_on: stamp, updated_on: stamp)
end

def make_user(login, label)
  password = SecureRandom.hex(24) + 'Ag3!'
  User.create!(login: login, firstname: label, lastname: '検証', mail: "#{login}@example.invalid",
               status: User::STATUS_ACTIVE, language: 'ja', mail_notification: 'none',
               password: password, password_confirmation: password)
end

def seed_write_test(reader, read_role, developer, day)
  project = Project.create!(identifier: "pilot-write-#{SecureRandom.hex(8)}", name: '架空・反映と復旧',
                            is_public: false, enabled_module_names: %w[issue_tracking time_tracking],
                            trackers: Tracker.all.to_a)
  editor = make_user('piloteditor', '反映専用')
  edit_role = Role.create!(name: '検証編集', assignable: false, permissions: [:view_issues, :edit_issues, :view_time_entries])
  Member.create!(project: project, user: reader, roles: [read_role])
  Member.create!(project: project, user: editor, roles: [edit_role])
  abort 'Invalid pilot roles' if editor.admin? || reader.admin? ||
    !editor.allowed_to?(:edit_issues, project) || reader.allowed_to?(:edit_issues, project)
  staff = (1..2).map { |n| make_user("pilot#{n}", "担当#{n}") }
  staff.each { |person| Member.create!(project: project, user: person, roles: [developer]) }
  # Independent issues avoid cascading date changes on parents and successors.
  tickets = staff.each_with_index.map do |person, i|
    Issue.create!(project: project, tracker: project.trackers.first, author: User.current,
                  assigned_to: person, subject: "架空作業#{i + 1}", start_date: day, due_date: day + 1,
                  estimated_hours: i.zero? ? 6 : nil, done_ratio: 0)
  end
  chain = staff.each_with_index.map do |person, i|
    Issue.create!(project: project, tracker: project.trackers.first, author: User.current,
                  assigned_to: person, subject: "架空の連動作業#{i + 1}", start_date: day + i, due_date: day + i,
                  estimated_hours: 6, done_ratio: 0)
  end
  IssueRelation.create!(issue_from: chain.first, issue_to: chain.last, relation_type: 'precedes', delay: 0)
  settings = { project: project.id.to_s, identifier: project.identifier,
               predecessor: chain.first.id.to_s, successor: chain.last.id.to_s,
               first: tickets.first.id.to_s, second: tickets.last.id.to_s,
               reader: reader.api_key, editor: editor.api_key }
  File.open('/tmp/pilot-write.json', File::WRONLY | File::CREAT | File::EXCL, 0600) { |f| f.write(settings.to_json) }
end

def seed_wbs_test(reader, read_role, developer, day)
  tracker = Tracker.order(:position).first!
  fields = { is_for_all: true, trackers: [tracker], visible: true }
  standard = IssueCustomField.create!(**fields, name: '標準工数', field_format: 'float')
  skill = IssueCustomField.create!(**fields, name: '工程', field_format: 'string')
  editor = make_user('pilotcreator', 'WBS作成専用')
  role = Role.create!(name: '検証WBS作成', assignable: false,
                      permissions: [:view_issues, :view_time_entries, :add_issues, :manage_subtasks, :manage_issue_relations])
  staff = (1..15).map { |n| make_user("pilot#{n}", "担当%02d" % n) }
  options = { is_public: false, enabled_module_names: %w[issue_tracking time_tracking], trackers: [tracker] }
  target = Project.create!(**options, identifier: "pilot-wbs-#{SecureRandom.hex(8)}", name: '架空・注文入力の改修')
  existing = Project.create!(**options, identifier: 'pilot-load', name: '架空・既存保守')
  [target, existing].each do |project|
    Member.create!(project: project, user: reader, roles: [read_role])
    Member.create!(project: project, user: editor, roles: [project == target ? role : read_role])
    staff.each { |person| Member.create!(project: project, user: person, roles: [developer]) }
  end
  abort 'Invalid pilot roles' if editor.admin? || reader.admin? || reader.allowed_to?(:add_issues, target) ||
    editor.allowed_to?(:add_issues, existing) || editor.allowed_to?(:delete_issues, target) ||
    !role.permissions.all? { |permission| editor.allowed_to?(permission, target) }
  load = Issue.create!(project: existing, tracker: tracker, author: User.current, assigned_to: staff.first,
                       subject: '既存保守の調査', start_date: day, due_date: day, estimated_hours: 6, done_ratio: 0)
  load.reload.custom_field_values = { standard.id.to_s => '6', skill.id.to_s => '調査' }
  load.save!
  settings = { project: target.id.to_s, identifier: target.identifier, tracker: tracker.id.to_s,
               projects: "#{target.id},#{existing.id}", members: staff.map(&:id).join(','),
               deadlines: "#{target.id}=#{day + 21},#{existing.id}=#{day}",
               standard: standard.id.to_s, skill: skill.id.to_s, reader: reader.api_key, editor: editor.api_key }
  File.open('/tmp/pilot-wbs.json', File::WRONLY | File::CREAT | File::EXCL, 0600) { |f| f.write(settings.to_json) }
end

def seed_portfolio(reader, read_role, developer, day)
  tracker = Tracker.order(:position).first!
  fields = { is_for_all: true, trackers: [tracker], visible: true }
  standard = IssueCustomField.create!(**fields, name: '標準工数', field_format: 'float')
  skill = IssueCustomField.create!(**fields, name: '工程', field_format: 'string')
  editor = make_user('pilotplanner', '案件作成専用')
  creator_role = Role.create!(name: '検証新規案件', assignable: false,
    permissions: [:view_issues, :view_time_entries, :add_subprojects, :add_issues, :manage_subtasks, :manage_issue_relations,
                  :select_project_publicity, :select_project_modules])
  Setting.new_project_user_role_id = creator_role.id.to_s
  staff = (1..15).map { |n| make_user("pilot#{n}", "担当%02d" % n) }
  nonce = SecureRandom.hex(8)
  parent = Project.create!(identifier: "pilot-team-#{nonce}", name: '架空・開発部の既存保守',
    is_public: false, enabled_module_names: %w[issue_tracking time_tracking], trackers: [tracker])
  Member.create!(project: parent, user: reader, roles: [read_role])
  Member.create!(project: parent, user: editor, roles: [creator_role])
  staff.each { |person| Member.create!(project: parent, user: person, roles: [developer]) }
  abort 'Invalid pilot roles' if editor.admin? || reader.admin? || reader.allowed_to?(:add_subprojects, parent) ||
    reader.allowed_to?(:add_issues, parent) || editor.allowed_to?(:edit_issues, parent) ||
    !editor.allowed_to?(:add_subprojects, parent) || Project.default_member_role != creator_role
  load = Issue.create!(project: parent, tracker: tracker, author: User.current, assigned_to: staff.first,
    subject: '既存保守の調査', start_date: day, due_date: day, estimated_hours: 6, done_ratio: 0)
  load.reload.custom_field_values = { standard.id.to_s => '6', skill.id.to_s => '調査' }
  load.save!
  priority = IssuePriority.active.reorder(:position).last!
  abort 'Urgent priority required' unless priority.position > load.priority.position
  settings = { projects: parent.id.to_s, identifier: parent.identifier, tracker: tracker.id.to_s,
               members: staff.map(&:id).join(','), deadlines: "#{parent.id}=#{day}",
               priority: priority.id.to_s, standard: standard.id.to_s, skill: skill.id.to_s,
               reader: reader.api_key, editor: editor.api_key }
  File.open('/tmp/pilot-portfolio.json', File::WRONLY | File::CREAT | File::EXCL, 0600) { |f| f.write(settings.to_json) }
end

def seed_calibration(reader, read_role, developer, day)
  tracker = Tracker.order(:position).first!
  fields = { is_for_all: true, trackers: [tracker], visible: true }
  standard = IssueCustomField.create!(**fields, name: '標準工数', field_format: 'float')
  skill = IssueCustomField.create!(**fields, name: '工程', field_format: 'string')
  staff = (1..15).map { |n| make_user("pilot#{n}", "担当%02d" % n) }
  labels = { "calibration-#{SecureRandom.hex(8)}" => '注文検索の追加', 'maintenance' => '割り込み保守',
             'history-a' => '過去案件A', 'history-b' => '過去案件B', 'history-c' => '過去案件C' }
  cohort = labels.map do |code, label|
    project = Project.create!(identifier: "pilot-#{code}", name: "架空・#{label}",
                              is_public: false, enabled_module_names: %w[issue_tracking time_tracking], trackers: [tracker])
    Member.create!(project: project, user: reader, roles: [read_role])
    staff.each { |person| Member.create!(project: project, user: person, roles: [developer]) }
    abort 'Invalid pilot reader' if reader.admin? || reader.allowed_to?(:add_issues, project) ||
      reader.allowed_to?(:edit_issues, project) || reader.allowed_to?(:log_time, project)
    project
  end
  target, existing, *history = cohort
  create_issue = lambda do |project, person, code, base, planned, first, last|
    issue = Issue.create!(project: project, tracker: tracker, author: User.current, assigned_to: person,
                          subject: code, start_date: first, due_date: last, estimated_hours: planned, done_ratio: 0)
    issue.reload.custom_field_values = { standard.id.to_s => base.to_s, skill.id.to_s => code }
    issue.save!
    issue
  end
  # The assigned developer's existing 6h estimate must survive all local corrections.
  create_issue.call(existing, staff[2], '実装', 8, 6, day, day)
  deadlines = ["#{target.id}=#{day + 21}", "#{existing.id}=#{day}"]
  history.each_with_index do |project, index|
    first = day - 28 * (3 - index)
    days = (first...(first + 28)).reject { |date| date.saturday? || date.sunday? }
    # Each 80h standard project took 82h. Record the work in shifts of at most 6h.
    [['調査', 8, 8], ['仕様書', 20, 15], ['実装', 28, 35], ['テスト', 16, 16], ['レビュー', 8, 8]].each_with_index do |(code, base, actual), i|
      dates = days.shift((actual + 5) / 6)
      issue = create_issue.call(project, staff[i], code, base, actual, dates.first, dates.last)
      dates.each_with_index { |date, j| record_time(issue, date, [6, actual - j * 6].min) }
      close_at(issue, dates.last)
    end
    deadlines << "#{project.id}=#{first + 25}"
  end
  settings = { project: target.id.to_s, identifier: target.identifier, tracker: tracker.id.to_s,
               projects: cohort.map(&:id).join(','), members: staff.map(&:id).join(','), deadlines: deadlines.join(','),
               standard: standard.id.to_s, skill: skill.id.to_s, key: reader.api_key }
  File.open('/tmp/pilot-reader.json', File::WRONLY | File::CREAT | File::EXCL, 0600) { |f| f.write(settings.to_json) }
end

def seed_risk(reader, read_role, developer, day)
  tracker = Tracker.order(:position).first!
  fields = { is_for_all: true, trackers: [tracker], visible: true }
  standard = IssueCustomField.create!(**fields, name: '標準工数', field_format: 'float')
  skill = IssueCustomField.create!(**fields, name: '工程', field_format: 'string')
  staff = (1..15).map { |n| make_user("pilot#{n}", "担当%02d" % n) }
  deadlines = []
  # Each completed project occupies at most four weekdays in a separate week.
  actuals = [6, 9, 10, 11, 12, 12, 15, 18, 21, 24]
  projects = [nil, *actuals].each_with_index.map do |actual, n|
    first = actual ? day - 7 * (actuals.length - n + 1) : day
    days = ((actual || 12) + 5) / 6
    project = Project.create!(identifier: n.zero? ? "pilot-risk-#{SecureRandom.hex(8)}" : "pilot-prior-#{n}",
                              name: n.zero? ? '架空・検索機能の追加' : "架空・過去の改修#{n}",
                              is_public: false, enabled_module_names: %w[issue_tracking time_tracking], trackers: [tracker])
    Member.create!(project: project, user: reader, roles: [read_role])
    staff.each { |person| Member.create!(project: project, user: person, roles: [developer]) }
    abort 'Invalid pilot reader' if reader.admin? || reader.allowed_to?(:add_issues, project) ||
      reader.allowed_to?(:edit_issues, project) || reader.allowed_to?(:log_time, project)
    issue = Issue.create!(project: project, tracker: tracker, author: User.current, assigned_to: staff.first,
                          subject: '実装', start_date: first, due_date: first + 1, estimated_hours: 12, done_ratio: 0)
    issue.reload.custom_field_values = { standard.id.to_s => '10', skill.id.to_s => '実装' }
    issue.save!
    if actual
      days.times { |i| record_time(issue, first + i, [6, actual - i * 6].min) }
      close_at(issue, first + days - 1)
    end
    deadlines << "#{project.id}=#{first + 1}"
    project
  end
  settings = { project: projects.first.id.to_s, identifier: projects.first.identifier,
               projects: projects.map(&:id).join(','), members: staff.map(&:id).join(','),
               deadlines: deadlines.join(','), standard: standard.id.to_s, skill: skill.id.to_s, key: reader.api_key }
  File.open('/tmp/pilot-reader.json', File::WRONLY | File::CREAT | File::EXCL, 0600) { |f| f.write(settings.to_json) }
end

case ARGV.fetch(0)
when 'seed', 'compete', 'write', 'wbs', 'calibrate', 'risk', 'ranking', 'portfolio'
  abort 'Requires an empty pilot' if Project.exists? || Issue.exists? || TimeEntry.exists?
  Redmine::DefaultData::Loader.load('ja') unless Tracker.exists?
  ActiveRecord::Base.transaction do
    password = SecureRandom.hex(24) + 'Ag3!'
    admin.update!(password: password, password_confirmation: password)
    Setting.rest_api_enabled = '1'
    Setting.login_required = '1'
    Setting.notified_events = []
    Setting.non_working_week_days = %w[6 7]
    reader = make_user('pilotreader', '参照専用')
    read_role = Role.create!(name: '検証閲覧', assignable: false, permissions: [:view_issues, :view_time_entries])
    developer = Role.where(builtin: 0, assignable: true).order(:id).first!
    if portfolio
      seed_portfolio(reader, read_role, developer, day)
      next
    end
    if risk || ranking
      seed_risk(reader, read_role, developer, day)
      next
    end
    if calibrate
      seed_calibration(reader, read_role, developer, day)
      next
    end
    if wbs
      seed_wbs_test(reader, read_role, developer, day)
      next
    end
    if write
      seed_write_test(reader, read_role, developer, day)
      next
    end
    staff = (1..15).map { |n| make_user("pilot#{n}", "担当%02d" % n) }
    if competition
      common = { is_for_all: true, trackers: Tracker.all.to_a, visible: true }
      standard = IssueCustomField.create!(**common, name: '標準工数', field_format: 'float')
      skill = IssueCustomField.create!(**common, name: '作業区分', field_format: 'string')
    end
    deadlines = []
    project_ids = []
    projects.each_with_index do |identifier, n|
      label = ['受注検索の改修', '請求書出力の追加', '在庫照合の改修'][n]
      project = Project.create!(identifier: identifier, name: "架空・#{label}", is_public: false,
                                enabled_module_names: %w[issue_tracking time_tracking], trackers: Tracker.all.to_a)
      project_ids << project.id
      version = Version.create!(project: project, name: '合意納期', effective_date: day + [4, 7, 8][n])
      deadlines << "#{project.id}=v#{version.id}"
      Member.create!(project: project, user: reader, roles: [read_role])
      group = staff.slice(n * 5, 5)
      members = competition ? (group | [staff[2], staff[7], staff[12]]) : group
      members.each { |person| Member.create!(project: project, user: person, roles: [developer]) }
      # Parallel trials with a linear WBS per project. The registered schedule deliberately
      # keeps the original test/review dates even when work finishes ahead of schedule.
      plan = [
        ['調査', -13, -11, 18, 100, [-13, -12, -11]],
        ['仕様書', -10, -5, 24, 100, [-10, -7, -6, -5]],
        ['実装', -4, 1, 24, 50, [-4, -3]],
        ['テスト', 2, n == 1 ? 4 : 3, n == 1 ? 18 : 12, 0, []],
        ['レビュー', n == 1 ? 7 : 4, n == 1 ? 7 : 4, 6, 0, []]
      ]
      if competition && n > 0
        # All three implementations compete for the same person. B and C are unstarted.
        group[2] = staff[2]
        plan[2..] = n == 1 ? [['実装', 2, 3, 12, 0, []], ['テスト', 4, 4, 6, 0, []], ['レビュー', 7, 7, 6, 0, []]] :
                             [['実装', 0, 1, 6, 0, []], ['テスト', 2, 2, 6, 0, []], ['レビュー', 3, 3, 6, 0, []]]
      end
      previous = nil
      plan.each_with_index do |(title, start, finish, hours, ratio, days), i|
        issue = Issue.create!(project: project, tracker: project.trackers.first, author: admin,
                              assigned_to: group[i], subject: title, start_date: day + start, due_date: day + finish,
                              estimated_hours: hours, done_ratio: ratio, fixed_version: version)
        if competition
          base = { [0, 3] => 8, [1, 2] => 10 }.fetch([n, i], hours)
          issue.reload.custom_field_values = { standard.id.to_s => base.to_s, skill.id.to_s => "#{('A'.ord + n).chr}#{title}" }
          issue.save!
        end
        if previous
          IssueRelation.create!(issue_from: previous, issue_to: issue, relation_type: 'precedes', delay: 0)
        end
        days.each { |offset| record_time(issue, day + offset, 6) }
        close_at(issue, day + finish) if ratio == 100
        previous = issue.reload
      end
    end
    settings = { projects: project_ids.join(','), members: staff.map(&:id).join(','),
                 deadlines: deadlines.join(','), key: reader.api_key }
    settings.merge!(standard: standard.id.to_s, skill: skill.id.to_s) if competition
    File.open('/tmp/pilot-reader.json', File::WRONLY | File::CREAT | File::EXCL, 0600) { |f| f.write(settings.to_json) }
  end
when 'rush'
  abort 'Unexpected pilot state' unless Project.order(:id).pluck(:identifier) == projects &&
    Issue.count == 15 && Issue.open.count == 9 && TimeEntry.count == 23
  ActiveRecord::Base.transaction do
    project = Project.create!(identifier: 'pilot-x', name: '架空・緊急障害対応', is_public: false,
                              enabled_module_names: %w[issue_tracking time_tracking], trackers: Tracker.all.to_a)
    person = User.find_by!(login: 'pilot3')
    Member.create!(project: project, user: person, roles: [Role.where(builtin: 0, assignable: true).order(:id).first!])
    Member.create!(project: project, user: User.find_by!(login: 'pilotreader'), roles: [Role.find_by!(name: '検証閲覧')])
    version = Version.create!(project: project, name: '当日復旧', effective_date: day)
    rush = Issue.create!(project: project, tracker: project.trackers.first, author: admin,
                         assigned_to: person, subject: '障害対応', start_date: day, due_date: day,
                         estimated_hours: 6, done_ratio: 0, fixed_version: version, priority: IssuePriority.active.last)
    path = '/tmp/pilot-reader.json'
    settings = JSON.parse(File.read(path))
    rush.reload.custom_field_values = { settings.fetch('standard') => '6', settings.fetch('skill') => '障害対応' }
    rush.save!
    settings['projects'] += ",#{project.id}"
    settings['deadlines'] += ",#{project.id}=v#{version.id}"
    File.write(path, settings.to_json)
  end
when 'interim'
  abort 'Unexpected pilot state' unless Project.order(:id).pluck(:identifier) == projects &&
    Issue.count == 15 && Issue.open.count == 9 && TimeEntry.count == 27
  ActiveRecord::Base.transaction do
    projects.each_with_index do |identifier, n|
      dev, test, review = Project.find_by!(identifier: identifier).issues.order(:id).last(3)
      # A requires another six hours. B finishes testing six hours early.
      # C receives a project-level interruption, and remains in progress.
      dev_days = [[0, 1, 2], [0, 1], [1, 2]][n]
      record_time(dev, day, 6, project_only: true) if n == 2
      dev_days.each { |k| record_time(dev, day + k, 6) }
      close_at(dev, day + dev_days.last)
      test_days = [[3, 4], [2, 3], [3]][n]
      test_days.each { |k| record_time(test, day + k, 6) }
      if n == 2
        test.reload.update!(done_ratio: 50)
        next
      end
      close_at(test, day + test_days.last)
      review_day = day + [7, 4][n]
      record_time(review, review_day, 6)
      close_at(review, review_day)
    end
  end
when 'final'
  abort 'Unexpected pilot state' unless Project.order(:id).pluck(:identifier) == projects &&
    Issue.count == 15 && Issue.open.count == 2 && TimeEntry.count == 42
  ActiveRecord::Base.transaction do
    test, review = Project.find_by!(identifier: projects.last).issues.order(:id).last(2)
    record_time(test, day + 8, 6)
    close_at(test, day + 8)
    record_time(review, day + 9, 6)
    close_at(review, day + 9)
  end
else
  abort 'Expected seed, interim or final'
end
puts "Redmine #{Redmine::VERSION} | projects=#{Project.count} issues=#{Issue.count} open=#{Issue.open.count} relations=#{IssueRelation.count} entries=#{TimeEntry.count} hours=#{TimeEntry.sum(:hours)}"
