# frozen_string_literal: true

require_relative 'workflow-trust-boundaries-lib'

module GitHubActionPinInputs
  ParseError = WorkflowYamlParser::ParseError
  SECRET_CONTEXT = /\$\{\{[^}]*\bsecrets\s*(?:\.|\[)/i

  def self.fields(node, context)
    raise ParseError, "#{context} must be a mapping at line #{node&.line || 1}" unless node&.map?

    node.value.each_with_object({}) do |(key, value), fields|
      normalized = key.tr('A-Z', 'a-z')
      if normalized == '<<' || fields.key?(normalized)
        raise ParseError, "ambiguous #{context} mapping at line #{value.line}: #{key.inspect}"
      end
      fields[normalized] = value
    end
  end

  def self.write_permission?(node)
    return false unless node
    return %w[write write-all].include?(node.scalar.downcase) if node.scalar?

    fields(node, 'permissions').values.any? { |value| value.scalar&.casecmp?('write') }
  end

  def self.secret_context?(node)
    return node.scalar.match?(SECRET_CONTEXT) if node.scalar?

    children = node.map? ? node.value.values : node.value
    children.any? { |child| secret_context?(child) }
  end

  def self.reference(node, lines)
    unless node.scalar? && !node.scalar.empty?
      raise ParseError, "uses must be a nonempty scalar at line #{node.line}"
    end

    # Only a comment immediately following this scalar belongs to the pin.
    suffix = lines.fetch(node.line - 1)[node.inline_end_column..] if node.inline_end_column
    comment = suffix&.match(/\A[ \t]+#[ \t]*(.*)/)&.[](1)&.strip
    [node.line, node.scalar, comment.to_s.empty? ? nil : comment]
  end

  def self.read(path)
    text = path.read(encoding: 'UTF-8')
    lines = text.lines
    document = WorkflowYamlParser.parse(path, text: text)
    workflow = fields(document, 'workflow')
    jobs = fields(workflow['jobs'], 'jobs').values.map { |node| fields(node, 'job') }
    uses = jobs.flat_map do |job|
      nodes = [job['uses']].compact
      steps = job['steps']
      if steps
        raise ParseError, "steps must be a sequence at line #{steps.line}" unless steps.seq?

        nodes.concat(steps.value.filter_map { |step| fields(step, 'step')['uses'] })
      end
      nodes.map { |node| reference(node, lines) }
    end

    reasons = []
    if secret_context?(document) || jobs.any? { |job| job['secrets']&.scalar&.casecmp?('inherit') }
      reasons << 'secret-bearing'
    end
    reasons << 'protected-environment' if jobs.any? { |job| job.key?('environment') }
    if ([workflow] + jobs).map { |fields| write_permission?(fields['permissions']) }.any?
      reasons << 'write-permission'
    end
    { uses: uses, scopeReasons: reasons }
  rescue ParseError, SystemCallError => e
    { error: e.message }
  end
end

puts JSON.generate(ARGV.map { |path| GitHubActionPinInputs.read(Pathname.new(path)) })
